using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Scripts;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Reset;

/// <summary>
/// What a script that finishes or removes jobs may resolve in its step, as the store reads it first: the awaiting
/// continuations of each job it may finish or remove, all the way down, and the batches of the members it may move,
/// with their awaiting batch continuations and theirs. A script cannot name keys of its own, so the store names every
/// key of them; the script checks that the sets it was told about still hold exactly what was read
/// (Scripts/Parts/resolve.lua), and the store reads again when they do not.
/// </summary>
/// <remarks>
/// The sets read are each one job's or one batch's, so each is read whole; a level of the tree is read in one round trip.
/// </remarks>
internal sealed class ResolutionPlan
{
    private static readonly ImmutableArray<RedisValue> _nodeFields =
    [
        RedisJobFields.State, RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.Condition, RedisJobFields.UniqueKey,
        RedisJobFields.ConcurrencyKey, RedisJobFields.RateLimitKey,
    ];

    private readonly IDatabaseAsync _database;
    private readonly RedisKeys _keys;
    private readonly List<Node> _nodes = [];
    private readonly Dictionary<string, int> _nodeNumbers = new(StringComparer.Ordinal);
    private readonly List<Parent> _parents = [];
    private readonly Dictionary<string, int> _parentNumbers = new(StringComparer.Ordinal);
    private readonly List<Batch> _batches = [];
    private readonly Dictionary<string, Batch> _batchesById = new(StringComparer.Ordinal);

    public ResolutionPlan(IDatabaseAsync database, RedisKeys keys)
    {
        _database = database;
        _keys = keys;
    }

    /// <summary>
    /// Starts reading the awaiting continuations of a job the script may finish or remove, unless the plan has it already;
    /// returns its number among the parents.
    /// </summary>
    public int AddParent(string id)
    {
        if (!_parentNumbers.TryGetValue(id, out var number))
        {
            _parents.Add(new Parent(id, _database.SortedSetRangeByRankAsync(_keys.Continuations(id))));
            number = _parents.Count;
            _parentNumbers.Add(id, number);
        }

        return number;
    }

    /// <summary>Starts reading a batch, unless the plan has it already: whether it is stored, and its awaiting continuations.</summary>
    public void AddBatch(string id)
    {
        if (!_batchesById.ContainsKey(id))
        {
            var batch = new Batch(id, _database.HashGetAsync(_keys.Batch(id), RedisJobFields.State), _database.SortedSetRangeByRankAsync(_keys.BatchContinuations(id)));
            _batches.Add(batch);
            _batchesById.Add(id, batch);
        }
    }

    /// <summary>
    /// The batch's number among the batches the plan passes, once <see cref="CompleteAsync"/> has read them; 0 when the
    /// batch is not stored, or was not added.
    /// </summary>
    public int BatchNumber(string id) => _batchesById.TryGetValue(id, out var batch) ? batch.Number : 0;

    /// <summary>
    /// Completes when every read the plan has started so far has, and fails as they do; for a caller that leaves the plan
    /// unused, so no read is left unobserved.
    /// </summary>
    public Task WhenReadAsync() =>
        Task.WhenAll(_parents.Select(p => (Task)p.Read).Concat(_batches.SelectMany(b => new Task[] { b.State, b.Read })));

    /// <summary>
    /// Reads what was added and, a level at a time, the continuations below: false when a continuation read is gone
    /// already, as another call changed the sets meanwhile, so the caller reads again.
    /// </summary>
    public async Task<bool> CompleteAsync()
    {
        // Every read of a level is awaited together first, so none is left unobserved when another fails or a level
        // ends the plan early.
        await WhenReadAsync().ConfigureAwait(false);
        var level = new List<string>();
        foreach (var parent in _parents)
        {
            parent.Children = await NumbersAsync(parent.Read, level).ConfigureAwait(false);
        }

        var stored = 0;
        foreach (var batch in _batches)
        {
            if ((await batch.State.ConfigureAwait(false)).IsNull)
            {
                continue;
            }

            batch.Number = ++stored;
            batch.Children = await NumbersAsync(batch.Read, level).ConfigureAwait(false);
        }

        while (level.Count > 0)
        {
            var reads = level.Select(id => (Id: id, Fields: _database.HashGetAsync(_keys.Job(id), RedisJobFields.Read(_nodeFields)), Children: _database.SortedSetRangeByRankAsync(_keys.Continuations(id))))
                .ToList();
            await Task.WhenAll(reads.SelectMany(r => new Task[] { r.Fields, r.Children })).ConfigureAwait(false);
            var next = new List<string>();
            foreach (var (id, fieldsRead, childrenRead) in reads)
            {
                var fields = await fieldsRead.ConfigureAwait(false);
                if (fields[0] != RedisText.Integer((int)JobState.Awaiting))
                {
                    return false;
                }

                var node = _nodes[_nodeNumbers[id] - 1];
                node.Queue = (string)fields[1]!;
                node.Priority = (int)RedisText.ParseInteger((string)fields[2]!);
                node.Condition = (string)fields[3]!;
                node.UniqueKey = (string?)fields[4];
                node.ConcurrencyKey = (string?)fields[5];
                node.RateLimitKey = (string?)fields[6];
                node.Children = await NumbersAsync(childrenRead, next).ConfigureAwait(false);
            }

            level = next;
        }

        return true;
    }

    /// <summary>
    /// Appends the plan to the call as the block Scripts/Parts/resolve.lua reads; returns the block's ARGV position.
    /// </summary>
    /// <param name="call">The script call.</param>
    /// <param name="now">The call's time.</param>
    /// <param name="node">The node the transitions it records are made by.</param>
    /// <param name="cancelledExpiry">The expiry of Cancelled jobs, their retention plus the grace, in whole seconds.</param>
    public int Write(ScriptCall call, long now, string node, long cancelledExpiry)
    {
        var start = call.Add(_nodes.Count);
        call.Add(call.Key(_keys.State(JobState.Awaiting)));
        call.Add(call.Key(_keys.State(JobState.Enqueued)));
        call.Add(call.Key(_keys.State(JobState.Cancelled)));
        call.Add(call.Key(_keys.Finished(JobState.Cancelled)));
        call.Add(call.Key(_keys.Enqueued));
        call.Add(call.Key(_keys.FinishedBatches));
        call.Add(cancelledExpiry);
        call.Add(_keys.NamespaceChannelName);
        call.Add(RedisText.Pack(RedisText.Integer(now), node));
        call.Add(_parents.Count);
        var stored = _batches.Where(b => b.Number > 0).ToList();
        call.Add(stored.Count);
        foreach (var each in _nodes)
        {
            call.Add(each.Id);
            call.Add(call.Key(_keys.Job(each.Id)));
            call.Add(call.Key(_keys.History(each.Id)));
            call.Add(call.Key(_keys.Continuations(each.Id)));
            call.Add(call.Key(_keys.Ready(each.Queue, each.Priority)));
            call.Add(call.Key(_keys.Priorities(each.Queue)));
            call.Add(each.UniqueKey is { } key ? call.Key(_keys.Unique(key)) : 0);
            call.Add(each.Priority);
            call.Add(each.Condition);
            call.Add(_keys.QueueChannelName(each.Queue));
            call.AddWaiting(_keys, each.ConcurrencyKey, each.RateLimitKey);
            AddNumbers(call, each.Children);
        }

        foreach (var parent in _parents)
        {
            call.Add(parent.Id);
            call.Add(call.Key(_keys.Continuations(parent.Id)));
            AddNumbers(call, parent.Children);
        }

        foreach (var batch in stored)
        {
            call.Add(batch.Id);
            call.Add(call.Key(_keys.Batch(batch.Id)));
            call.Add(call.Key(_keys.BatchContinuations(batch.Id)));
            call.Add(call.Key(_keys.BatchMembers(batch.Id)));
            AddNumbers(call, batch.Children);
        }

        return start;
    }

    private static void AddNumbers(ScriptCall call, IReadOnlyList<int> numbers)
    {
        call.Add(numbers.Count);
        foreach (var number in numbers)
        {
            call.Add(number);
        }
    }

    /// <summary>The numbers of the continuations a set read names, each added to the plan and to the next level to read.</summary>
    private async Task<IReadOnlyList<int>> NumbersAsync(Task<RedisValue[]> read, List<string> level)
    {
        var numbers = new List<int>();
        foreach (var value in await read.ConfigureAwait(false))
        {
            var id = (string)value!;
            if (!_nodeNumbers.TryGetValue(id, out var number))
            {
                _nodes.Add(new Node(id));
                number = _nodes.Count;
                _nodeNumbers.Add(id, number);
                level.Add(id);
            }

            numbers.Add(number);
        }

        return numbers;
    }

    private sealed class Node(string id)
    {
        public string Id { get; } = id;

        public string Queue { get; set; } = "";

        public int Priority { get; set; }

        public string Condition { get; set; } = "";

        public string? UniqueKey { get; set; }

        public string? ConcurrencyKey { get; set; }

        public string? RateLimitKey { get; set; }

        public IReadOnlyList<int> Children { get; set; } = [];
    }

    private sealed class Parent(string id, Task<RedisValue[]> read)
    {
        public string Id { get; } = id;

        public Task<RedisValue[]> Read { get; } = read;

        public IReadOnlyList<int> Children { get; set; } = [];
    }

    private sealed class Batch(string id, Task<RedisValue> state, Task<RedisValue[]> read)
    {
        public string Id { get; } = id;

        public Task<RedisValue> State { get; } = state;

        public Task<RedisValue[]> Read { get; } = read;

        public int Number { get; set; }

        public IReadOnlyList<int> Children { get; set; } = [];
    }
}

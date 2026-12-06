using System.Globalization;
using System.Text.RegularExpressions;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Fills a namespace with copies of jobs the store wrote, so a test seeds a million jobs in seconds while every key and
/// index entry of each copy is one the store's own scripts laid out: a copy takes a new sequence number and id, copies of
/// the template's keys (its hash, history, entries, log and result, with their expiry), and an entry of its own in every
/// index set, ready list and set that lists the template, scored by its own sequence number where the template's entry
/// is scored by the template's, and by the template's time elsewhere. Its creation time is spread over a span, so
/// creation times rise with sequence numbers as the store's own would.
/// </summary>
/// <remarks>
/// The copies are written by a script of the test's own on a server of the test's own, which builds key names it does
/// not declare; the store's own scripts never do. A template must hold no unique key, no lease and no batch, which the
/// copies would share with it.
/// </remarks>
internal static partial class JobClones
{
    /// <summary>Copies the templates round after round, each as many times a round as its count spreads it over the rounds.</summary>
    private const string _script = """
        local base = ARGV[1]
        local rounds = tonumber(ARGV[2])
        local first = tonumber(ARGV[3])
        local last = tonumber(ARGV[4])
        local half = tonumber(ARGV[5])
        local start = tonumber(ARGV[6])
        local span = tonumber(ARGV[7])
        local total = tonumber(ARGV[8])
        local g = tonumber(ARGV[9])
        local count = tonumber(ARGV[10])
        local templates = {}
        local a = 11
        local function list()
            local n = tonumber(ARGV[a])
            a = a + 1
            local items = {}
            for i = 1, n do
                items[i] = ARGV[a]
                a = a + 1
            end
            return items
        end
        for j = 1, count do
            local t = { id = ARGV[a], copies = tonumber(ARGV[a + 1]) }
            a = a + 2
            t.suffixes = list()
            t.bySequence = list()
            t.byTime = list()
            t.lists = list()
            t.sets = list()
            templates[j] = t
        end
        for r = first, last - 1 do
            for j = 1, count do
                local t = templates[j]
                for c = 1, math.floor((r + 1) * t.copies / rounds) - math.floor(r * t.copies / rounds) do
                    local seq = redis.call('INCR', base .. 'sequence')
                    local id = string.format('%019d', seq)
                    local s = string.format('%d', seq)
                    for _, suffix in ipairs(t.suffixes) do
                        redis.call('COPY', base .. 'job:' .. t.id .. suffix, base .. 'job:' .. id .. suffix)
                    end
                    local created = start + math.floor(((2 * g + half) * span) / (2 * total))
                    redis.call('HSET', base .. 'job:' .. id, 'seq', s, 'created', string.format('%d', created))
                    for _, key in ipairs(t.bySequence) do
                        redis.call('ZADD', key, s, id)
                    end
                    for i = 1, #t.byTime, 2 do
                        redis.call('ZADD', t.byTime[i], t.byTime[i + 1], id)
                    end
                    for _, key in ipairs(t.lists) do
                        redis.call('RPUSH', key, id)
                    end
                    for _, key in ipairs(t.sets) do
                        redis.call('SADD', key, id)
                    end
                    g = g + 1
                end
            end
        end
        return g
        """;

    // The end of the name of a job's set of children.
    private const string _children = ":children";

    /// <summary>A template's keys and every collection that lists it, as the copies need them.</summary>
    public sealed record Template(
        string Id,
        long Sequence,
        int Copies,
        IReadOnlyList<string> Suffixes,
        IReadOnlyList<string> BySequence,
        IReadOnlyList<(string Key, string Score)> ByTime,
        IReadOnlyList<string> Lists,
        IReadOnlyList<string> Sets);

    /// <summary>
    /// Finds, for each template, its keys and the collections that list it among every key under
    /// <paramref name="prefix"/>, which then holds only the templates and records of a few hundred.
    /// </summary>
    /// <param name="jobs">The namespace's keys' start, <c>&lt;prefix&gt;{_shared}{&lt;namespace&gt;}:</c>.</param>
    public static async Task<IReadOnlyList<Template>> FindAsync(
        RedisServer server, string prefix, string jobs, IReadOnlyList<(string Id, int Copies)> templates)
    {
        var admin = server.AdminDatabase;
        var keys = new List<(string Key, RedisType Type)>();
        await foreach (var key in server.AdminServer.KeysAsync(0, prefix + "*", pageSize: 1000))
        {
            keys.Add((key.ToString(), await admin.KeyTypeAsync(key)));
        }

        var found = new List<Template>();
        foreach (var (id, copies) in templates)
        {
            var own = jobs + "job:" + id;
            // A job's set of children lists other jobs: the copies of a child enter their parent's, and a copy has none of its own.
            var suffixes = keys.Where(k => (k.Key == own || k.Key.StartsWith(own + ":", StringComparison.Ordinal)) && !k.Key.EndsWith(_children, StringComparison.Ordinal))
                .Select(k => k.Key[own.Length..]).ToList();
            var others = keys.Where(k => !k.Key.StartsWith(jobs + "job:", StringComparison.Ordinal) || k.Key.EndsWith(_children, StringComparison.Ordinal)).ToList();
            var scores = others.Where(k => k.Type == RedisType.SortedSet).Select(k => (k.Key, Score: admin.SortedSetScoreAsync(k.Key, id))).ToList();
            var positions = others.Where(k => k.Type == RedisType.List).Select(k => (k.Key, At: admin.ExecuteAsync("LPOS", k.Key, id))).ToList();
            var members = others.Where(k => k.Type == RedisType.Set).Select(k => (k.Key, In: admin.SetContainsAsync(k.Key, id))).ToList();
            var sequence = long.Parse((string)(await admin.HashGetAsync(own, "seq"))!, CultureInfo.InvariantCulture);
            var bySequence = new List<string>();
            var byTime = new List<(string, string)>();
            foreach (var (key, read) in scores)
            {
                if (await read is not { } score)
                {
                    continue;
                }

                if (TimeScored().IsMatch(key))
                {
                    byTime.Add((key, ((long)score).ToString(CultureInfo.InvariantCulture)));
                }
                else
                {
                    ((long)score).Should().Be(sequence, "{0} is scored by sequence number unless the layout scores it by a time", key);
                    bySequence.Add(key);
                }
            }

            var lists = new List<string>();
            foreach (var (key, at) in positions)
            {
                if (!(await at).IsNull)
                {
                    lists.Add(key);
                }
            }

            var sets = new List<string>();
            foreach (var (key, member) in members)
            {
                if (await member)
                {
                    sets.Add(key);
                }
            }

            found.Add(new Template(id, sequence, copies, suffixes, bySequence, byTime, lists, sets));
        }

        return found;
    }

    /// <summary>
    /// Writes the templates' copies of one half: <paramref name="rounds"/> rounds, each copying every template whose
    /// copies fall in it, in steps of <paramref name="step"/> rounds a script call. The copies of the half get creation
    /// times over <paramref name="span"/> up to <paramref name="end"/>, half 0 the even and half 1 the odd places of the
    /// span, so either half alone spreads over all of it.
    /// </summary>
    /// <returns>How many copies the half wrote.</returns>
    public static async Task<long> WriteAsync(
        IDatabase admin, string jobs, IReadOnlyList<Template> templates, int half, int rounds, int step, DateTimeOffset end, TimeSpan span)
    {
        var total = templates.Sum(t => (long)t.Copies);
        var start = (end - span).ToUnixTimeMilliseconds() * 1000;
        long written = 0;
        for (var first = 0; first < rounds; first += step)
        {
            var arguments = new List<RedisValue>
            {
                jobs, rounds, first, Math.Min(rounds, first + step), half, start, (long)(span.Ticks / TimeSpan.TicksPerMicrosecond), total, written,
                templates.Count,
            };
            foreach (var template in templates)
            {
                arguments.Add(template.Id);
                arguments.Add(template.Copies);
                Add(arguments, template.Suffixes);
                Add(arguments, template.BySequence);
                Add(arguments, [.. template.ByTime.SelectMany(t => new[] { t.Key, t.Score })]);
                Add(arguments, template.Lists);
                Add(arguments, template.Sets);
            }

            written = (long)await admin.ScriptEvaluateAsync(_script, [], [.. arguments]);
        }

        return written;
    }

    private static void Add(List<RedisValue> arguments, IReadOnlyList<string> items)
    {
        arguments.Add(items.Count);
        arguments.AddRange(items.Select(i => (RedisValue)i));
    }

    /// <summary>The sorted sets the layout scores by a time rather than a sequence number.</summary>
    [GeneratedRegex(@":(scheduled|retry|leases|enqueued|finished:[a-z-]+|concurrency:.*:waiting|rate:.*:waiting)$", RegexOptions.CultureInvariant)]
    private static partial Regex TimeScored();
}

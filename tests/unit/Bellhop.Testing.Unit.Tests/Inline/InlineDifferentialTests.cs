using Bellhop.Jobs;

namespace Bellhop.Testing.Tests.Inline;

/// <summary>
/// The same calls, from seeded random cases, on an Inline harness and on a harness in the normal mode that drains after
/// each call: unique keys and concurrency keys decide the same, so the calls give the same answers and leave the same
/// jobs in the same states.
/// </summary>
public sealed class InlineDifferentialTests
{
    private const int _cases = 30;

    private const int _callsPerCase = 12;

    private static readonly string?[] _uniqueKeys = [null, "u0", "u1", "u2"];

    private static readonly DuplicatePolicy[] _policies = Enum.GetValues<DuplicatePolicy>();

    private static readonly ContinuationCondition[] _conditions =
        [ContinuationCondition.OnSuccess, ContinuationCondition.OnFailure, ContinuationCondition.OnCompletion];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-134")]
    [Trait("Req", "TECH-102")]
    public async Task TheSameCalls_InlineAndInTheNormalMode_GiveTheSameAnswers_AndLeaveTheSameJobsInTheSameStates()
    {
        var answers = new List<string>();
        for (var seed = 1; seed <= _cases; seed++)
        {
            var calls = Generate(new Random(seed));

            var inline = await PlayAsync(calls, inline: true);
            var normal = await PlayAsync(calls, inline: false);

            inline.Answers.Should().Equal(normal.Answers, $"seed {seed}: each call answers the same: {string.Join("; ", calls)}");
            inline.Jobs.Should().Equal(normal.Jobs, $"seed {seed}: the same jobs are created, and end in the same states");
            inline.Runs.Should().Equal(normal.Runs, $"seed {seed}: the same jobs ran, in the same order");
            answers.AddRange(inline.Answers);
        }

        // The cases reach each answer a key can give, so the comparison is not of calls that never collide.
        answers.Count(answer => answer.Contains("duplicate of", StringComparison.Ordinal)).Should().BeGreaterThanOrEqualTo(10);
        answers.Count(answer => answer.Contains(nameof(DuplicateJobException), StringComparison.Ordinal)).Should().BeGreaterThanOrEqualTo(5);
    }

    private static List<Call> Generate(Random random)
    {
        var calls = new List<Call>(_callsPerCase);
        for (var i = 0; i < _callsPerCase; i++)
        {
            var kind = (CallKind)random.Next(Enum.GetValues<CallKind>().Length);
            calls.Add(new Call(
                kind,
                Key: (i + 1) * 10,
                _uniqueKeys[random.Next(_uniqueKeys.Length)],
                _policies[random.Next(_policies.Length)],
                OtherUnique: _uniqueKeys[random.Next(_uniqueKeys.Length)],
                Parent: random.Next(int.MaxValue),
                _conditions[random.Next(_conditions.Length)]));
        }

        return calls;
    }

    private static async Task<Outcome> PlayAsync(IReadOnlyList<Call> calls, bool inline)
    {
        var script = new Script();
        foreach (var call in calls.Where(call => call.Kind == CallKind.Keyed))
        {
            // The holder of the concurrency key enqueues a job with the key: deferred inline, drained next in the normal mode.
            script.On(call.Key, (_, _, client, ct) => client.EnqueueAsync(new TenantJob(call.Key + 1), ct: ct));
        }

        await using var harness = await InlineHarness.StartAsync(script, inline: inline);
        var answers = new List<List<object>>();
        var seen = new List<JobId>();
        foreach (var call in calls)
        {
            List<object> answer;
            try
            {
                var results = await CallAsync(harness.Client, call, seen);
                seen.AddRange(results.Select(result => result.JobId));
                answer = [.. results.Select(result => (object)(result.WasDuplicate, result.JobId))];
            }
            catch (DuplicateJobException exception)
            {
                answer = [(nameof(DuplicateJobException), exception.ExistingJobId)];
            }

            if (!inline)
            {
                await harness.RunPendingAsync(Ct);
            }

            answers.Add(answer);
        }

        var infos = harness.Jobs<IJob>();
        var payloads = harness.Enqueued<IJob>();
        var index = infos.Select((info, i) => (info.Id, i)).ToDictionary(entry => entry.Id, entry => entry.i);
        string Indexed(object part) => part switch
        {
            (bool duplicate, JobId id) => $"{(duplicate ? "duplicate of" : "created")} #{index[id]}",
            (string refused, JobId id) => $"{refused} naming #{index[id]}",
            _ => throw new InvalidOperationException($"No answer of the shape {part}."),
        };

        return new Outcome(
            [.. answers.Select(answer => string.Join(", ", answer.Select(Indexed)))],
            [.. infos.Select((info, i) => new JobRecord(
                payloads[i].ToString()!,
                info.State,
                info.UniqueKey,
                info.ConcurrencyKey,
                info.ScheduledAt,
                info.ParentId is { } parent ? index[parent] : null,
                info.ContinuationCondition))],
            [.. script.Runs.Select(run => run.Key)]);
    }

    private static async Task<IReadOnlyList<EnqueueResult>> CallAsync(IJobClient client, Call call, List<JobId> seen)
    {
        var options = new EnqueueOptions { UniqueKey = call.Unique, DuplicatePolicy = call.Policy };
        var other = new EnqueueOptions { UniqueKey = call.OtherUnique, DuplicatePolicy = call.Policy };
        switch (call.Kind)
        {
            case CallKind.Enqueue:
                return [await client.EnqueueAsync(new ScriptedJob(call.Key), options, Ct)];
            case CallKind.Schedule:
                return [await client.ScheduleAsync(new ScriptedJob(call.Key), TimeSpan.FromHours(1 + (call.Parent % 3)), options, Ct)];
            case CallKind.Keyed:
                return [await client.EnqueueAsync(new TenantJob(call.Key), options, Ct)];
            case CallKind.Chain:
                return await client.ChainAsync(
                    [new ChainStep(new ScriptedJob(call.Key), options), new ChainStep(new ScriptedJob(call.Key + 1), other), new ChainStep(new ScriptedJob(call.Key + 2))],
                    Ct);
            case CallKind.EnqueueMany:
                // A bulk enqueue refuses two jobs with one unique key, in either mode.
                var second = call.OtherUnique == call.Unique ? null : other;
                return await client.EnqueueManyAsync(
                    new[] { new ScriptedJob(call.Key), new ScriptedJob(call.Key + 1) }, job => job.Key == call.Key ? options : second, Ct);
            default:
                if (seen.Count == 0)
                {
                    return [await client.EnqueueAsync(new ScriptedJob(call.Key), ct: Ct)];
                }

                return [await client.ContinueWithAsync(seen[call.Parent % seen.Count], new ScriptedJob(call.Key), call.Condition, ct: Ct)];
        }
    }

    private enum CallKind
    {
        Enqueue,
        Schedule,
        Keyed,
        Chain,
        EnqueueMany,
        ContinueWith,
    }

    private sealed record Call(
        CallKind Kind, int Key, string? Unique, DuplicatePolicy Policy, string? OtherUnique, int Parent, ContinuationCondition Condition);

    private sealed record JobRecord(
        string Job, JobState State, string? UniqueKey, string? ConcurrencyKey, DateTimeOffset? ScheduledAt, int? Parent, ContinuationCondition? Condition);

    private sealed record Outcome(IReadOnlyList<string> Answers, IReadOnlyList<JobRecord> Jobs, IReadOnlyList<int> Runs);
}

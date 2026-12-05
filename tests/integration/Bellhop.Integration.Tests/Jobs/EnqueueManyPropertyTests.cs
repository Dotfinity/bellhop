using Bellhop.Jobs;
using Bellhop.Serialization;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// All or none, over random bulk calls: random sizes, random unique keys under every policy, and a random fault around
/// the store's write (none, failed before it, its answer lost after it, or the caller's cancellation), checked against a
/// model of which keys are held.
/// </summary>
public sealed class EnqueueManyPropertyTests
{
    private const int _callsPerCase = 8;

    private static readonly string[] _keyPool = ["k0", "k1", "k2", "k3", "k4", "k5"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private enum Fault
    {
        None,
        FailsBeforeWriting,
        AnswerLostAfterWriting,
        Cancelled,
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-152")]
    public async Task EveryCallsJobs_AreAllStoredOrNone_AndEveryCallThatReturned_HasAllOfThemStored()
    {
        await RandomCases.ForAllAsync(60, async random =>
        {
            await using var test = await KeyTest.StartAsync();
            var holders = new Dictionary<string, JobId>(StringComparer.Ordinal);
            for (var call = 0; call < _callsPerCase; call++)
            {
                var size = random.Next(0, 13);
                var jobs = Enumerable.Range(0, size).Select(i => new PlainJob($"call-{call}", i)).ToArray();
                var keys = _keyPool.OrderBy(_ => random.Next()).ToArray();
                var options = jobs.Select((_, i) => random.Next(3) == 0 && i < keys.Length
                        ? new EnqueueOptions { UniqueKey = keys[i], DuplicatePolicy = random.Pick(Enum.GetValues<DuplicatePolicy>()) }
                        : null)
                    .ToArray();
                var fault = random.Pick(Enum.GetValues<Fault>());
                var refused = options.Any(o => o is { DuplicatePolicy: DuplicatePolicy.Error } && holders.ContainsKey(o.UniqueKey!));
                var creatable = Enumerable.Range(0, size).Where(i => options[i]?.UniqueKey is not { } key || !holders.ContainsKey(key)).ToList();
                var what = $"call {call}: {size} jobs, {fault}, {(refused ? "refused" : $"{creatable.Count} creatable")}";

                test.Node.Store.BulkCreateFailure = fault == Fault.FailsBeforeWriting ? new IOException("connection reset") : null;
                test.Node.Store.BulkCreateAnswerLost = fault == Fault.AnswerLostAfterWriting ? new TimeoutException("the answer was lost") : null;
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                if (fault == Fault.Cancelled)
                {
                    await cancel.CancelAsync();
                }

                IReadOnlyList<EnqueueResult>? results = null;
                try
                {
                    results = await test.Node.Client.EnqueueManyAsync(jobs, job => options[job.Count], cancel.Token);
                }
                catch (Exception exception) when (exception is IOException or TimeoutException or DuplicateJobException or OperationCanceledException)
                {
                }

                var stored = await StoredOfAsync(test, $"call-{call}");
                stored.Count.Should().BeOneOf([0, creatable.Count], $"{what}: a call's jobs are all stored or none");
                if (results is not null)
                {
                    stored.Should().HaveCount(creatable.Count, $"{what}: the call returned, so all of its jobs are stored");
                    results.Should().HaveCount(size);
                    for (var i = 0; i < size; i++)
                    {
                        if (creatable.Contains(i))
                        {
                            results[i].WasDuplicate.Should().BeFalse(what);
                            stored[results[i].JobId].Should().Be(i, $"{what}: result {i} is job {i}'s id");
                        }
                        else
                        {
                            results[i].Should().Be(new EnqueueResult(holders[options[i]!.UniqueKey!], WasDuplicate: true), what);
                        }
                    }
                }

                var written = !refused && fault is Fault.None or Fault.AnswerLostAfterWriting;
                stored.Should().HaveCount(written ? creatable.Count : 0, $"{what}: the model says whether the store wrote the call");
                var returns = size == 0 ? fault != Fault.Cancelled : fault == Fault.None && !refused;
                (results is not null).Should().Be(returns, $"{what}: the call returns unless it was faulted or refused");
                foreach (var (id, index) in stored)
                {
                    if (options[index]?.UniqueKey is { } key)
                    {
                        holders.Add(key, id);
                    }
                }
            }
        });
    }

    /// <summary>The stored jobs of one call, by id, with each one's place in the call.</summary>
    private static async Task<Dictionary<JobId, int>> StoredOfAsync(KeyTest test, string call)
    {
        var serializer = new SystemTextJsonJobSerializer();
        return (await KeyHolders.AllJobsAsync(test.Store))
            .Select(job => (job.Id, Job: (PlainJob)serializer.Deserialize(job.Payload, typeof(PlainJob))!))
            .Where(job => job.Job.To == call)
            .ToDictionary(job => job.Id, job => job.Job.Count);
    }
}

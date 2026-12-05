using System.Collections.Concurrent;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Execution;

/// <summary>
/// A run's failure and progress message are stored with the payload's [Sensitive] values masked, on a worker and inline:
/// masked before they are cut to the store's limit, so a value at the cut leaves no part of it behind, and a progress
/// message the mask lengthens is cut again without splitting a pair. Bellhop's timeout exception, which wraps the
/// handler's, is masked too. A payload whose values cannot be found leaves the texts as written, for the dashboard to
/// withhold. In-memory store, fake clocks.
/// </summary>
public sealed class SensitiveStoredTextTests
{
    // No run of three of its characters occurs in the filler, the stack frames or the texts around it.
    private const string Key = "Zq7Vw9Kp2Jm4";
    private const string Password = "pw-Hx5Rt";
    private const long Account = 73915046;
    private const string Mask = "***";
    private const string TruncatedMarker = " [truncated]";

    // How much of the value a text cut before masking would keep.
    private const int KeptBeforeCut = 5;

    private static readonly EnqueueOptions Once = new() { MaxAttempts = 1, Timeout = TimeSpan.FromDays(30) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<bool, string> FailureLimits => new()
    {
        { false, nameof(JobFailure.Message) },
        { false, nameof(JobFailure.StackTrace) },
        { true, nameof(JobFailure.Message) },
        { true, nameof(JobFailure.StackTrace) },
    };

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(FailureLimits))]
    public async Task AFailureQuotingAValueAtTheStoresLimit_IsStoredWithTheMask_AndNoPartOfTheValue(bool inline, string cutText)
    {
        var typePrefix = $"{typeof(InvalidOperationException).FullName}: ";
        var message = cutText == nameof(JobFailure.Message)
            ? Straddling(JobFailure.MaxMessageLength, before: 0)
            : Straddling(JobFailure.MaxStackTraceLength, before: typePrefix.Length);

        var (store, id) = await RunAsync(inline, Job("fail", Key), (_, _, _) => throw new InvalidOperationException(message));

        var failure = await StoredFailureAsync(store, id);
        failure.ExceptionType.Should().Be(typeof(InvalidOperationException).FullName);
        var cut = cutText == nameof(JobFailure.Message) ? failure.Message : failure.StackTrace;
        cut.Should().EndWith(TruncatedMarker, "the text is longer than the store keeps, so it is cut where the value was");
        cut.Should().Contain(Mask, "the value is masked before the cut, so the mask is kept in its place");
        PiecesOfTheKeyIn(failure.Message + "\n" + failure.StackTrace).Should().BeEmpty("no part of the value is left at the cut");
    }

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-138")]
    public async Task AHandlerThrowingOperationCanceledQuotingAValueAfterItsTimeout_IsStoredAsTheTimeout_WithTheValueMasked()
    {
        var options = new EnqueueOptions { MaxAttempts = 1, Timeout = TimeSpan.FromMinutes(1) };

        var (store, id) = await RunAsync(inline: false, Job("timeout", Key), async (job, _, ct) =>
        {
            try
            {
                await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
#pragma warning disable MA0054 // The handler's failure is this exception alone, as a real one's would be.
                throw new OperationCanceledException($"cancelled while sending with {job.ApiKey}", ct);
#pragma warning restore MA0054
            }
        }, options);

        var failure = await StoredFailureAsync(store, id);
        failure.ExceptionType.Should().Be(typeof(TimeoutException).FullName, "the handler threw after its timeout was signalled");
        failure.StackTrace.Should().Contain($"cancelled while sending with {Mask}", "Bellhop's exception wraps the handler's, whose message is masked");
        PiecesOfTheKeyIn(failure.Message + "\n" + failure.StackTrace).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-166")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProgressMessageQuotingAValue_IsStoredWithTheMask(bool inline)
    {
        var (store, id) = await RunAsync(inline, Job("progress", Key), (job, ctx, _) =>
            ctx.ReportProgressAsync(0.5, $"sending with {job.ApiKey} to {job.Login.User}"));

        var progress = store.Job(id).Progress;
        progress.Should().NotBeNull();
        progress!.Message.Should().Be($"sending with {Mask} to visible-user");
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-166")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AProgressMessageTheMaskLengthens_IsStoredCutToTheLimit_NeverBetweenTheHalvesOfAPair(bool inline, bool pairAtTheCut)
    {
        // A one-character value, ten times, each masked by three: the message of the limit's length grows by twenty.
        const string Value = "Q";
        const string Pair = "\U0001F600";
        var growth = 10 * (Mask.Length - Value.Length);
        var values = string.Concat(Enumerable.Repeat(Value + ".", 10));
        var message = pairAtTheCut
            ? values + new string('x', JobProgress.MaxMessageLength - 1 - growth - values.Length) + Pair + new string('x', growth - 1)
            : Pair + values + new string('x', JobProgress.MaxMessageLength - Pair.Length - values.Length);
        message.Length.Should().Be(JobProgress.MaxMessageLength, "the message itself fits");
        var masked = message.Replace(Value, Mask, StringComparison.Ordinal);
        var expected = pairAtTheCut ? masked[..(JobProgress.MaxMessageLength - 1)] : masked[..JobProgress.MaxMessageLength];

        var (store, id) = await RunAsync(inline, Job("cut", Value), (_, ctx, _) => ctx.ReportProgressAsync(0.5, message));

        var stored = store.Job(id).Progress!.Message!;
        stored.Should().Be(expected, pairAtTheCut ? "the pair the limit falls in is left out whole" : "the masked text is cut to the limit");
        char.IsHighSurrogate(stored[^1]).Should().BeFalse("no half of a pair is stored");
        stored.Should().NotContain(Value);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APayloadWhoseValuesCannotBeFound_LeavesTheStoredTextsAsTheHandlerWroteThem(bool inline)
    {
        // The payload is not JSON, so no value can be told apart: the dashboard withholds these texts instead.
        var (store, id) = await RunAsync(
            inline,
            Job("unreadable", Key),
            async (job, ctx, _) =>
            {
                await ctx.ReportProgressAsync(0.5, $"sending with {job.ApiKey}");
                throw new InvalidOperationException($"refused {job.ApiKey}");
            },
            configure: b => b.Services.AddSingleton<IJobSerializer>(new PrefixedSerializer()));

        store.Job(id).Payload.Should().StartWith(PrefixedSerializer.Prefix, "the payload is stored in the serializer's own format");
        store.Job(id).Progress!.Message.Should().Be($"sending with {Key}");
        (await StoredFailureAsync(store, id)).Message.Should().Be($"refused {Key}");
    }

    /// <summary>A message of filler with the key starting <see cref="KeptBeforeCut"/> characters before where a text it starts <paramref name="before"/> characters into is cut.</summary>
    private static string Straddling(int limit, int before) =>
        new string('x', limit - TruncatedMarker.Length - KeptBeforeCut - before) + Key + "-" + new string('y', 100);

    private static SensitiveJob Job(string label, string key) => new(label, "visible-name", key, Account, new SensitiveLogin("visible-user", Password));

    private static List<string> PiecesOfTheKeyIn(string text) =>
        [.. Enumerable.Range(0, Key.Length - 2).Select(i => Key.Substring(i, 3)).Where(piece => text.Contains(piece, StringComparison.Ordinal))];

    private static async Task<JobFailure> StoredFailureAsync(InMemoryJobStore store, JobId id) =>
        (await store.GetJobHistoryAsync(id, Ct))!.Select(t => t.Failure).OfType<JobFailure>().Should().ContainSingle().Subject;

    /// <summary>
    /// Runs one job on a worker, or inline in the enqueue call, until it has succeeded or been dead-lettered; the handler
    /// runs <paramref name="step"/>.
    /// </summary>
    private static async Task<(InMemoryJobStore Store, JobId Id)> RunAsync(
        bool inline,
        SensitiveJob job,
        Func<SensitiveJob, JobContext, CancellationToken, Task> step,
        EnqueueOptions? options = null,
        Action<BellhopBuilder>? configure = null)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var ran = new ConcurrentQueue<JobId>();
        var script = new SensitiveScript().On(job.Label, (received, ctx, _, ct) =>
        {
            ran.Enqueue(ctx.JobId);
            return step((SensitiveJob)received, ctx, ct);
        });
        await using var node = await JobNode.StartAsync(store, worker: !inline, configure: b =>
        {
            if (inline)
            {
                b.EnableInlineExecution();
            }

            b.AddSensitiveJobs(script);
            configure?.Invoke(b);
        });

        if (inline)
        {
            try
            {
                await node.Client.EnqueueAsync(job, options ?? Once, Ct);
            }
            catch (InvalidOperationException)
            {
                // The handler's own failure, which the inline enqueue call throws once the job is dead-lettered.
            }

            return (store, ran.Should().ContainSingle().Subject);
        }

        var id = (await node.Client.EnqueueAsync(job, options ?? Once, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State is JobState.Succeeded or JobState.DeadLettered, "the job has ended");
        return (store, id);
    }

    /// <summary>A serializer whose payloads are JSON behind a prefix, so they are not JSON themselves.</summary>
    private sealed class PrefixedSerializer : IJobSerializer
    {
        public const string Prefix = "v1:";

        public string Serialize(object job, Type jobType) => Prefix + JsonSerializer.Serialize(job, jobType);

        public object? Deserialize(string payload, Type jobType) => JsonSerializer.Deserialize(payload[Prefix.Length..], jobType);
    }
}

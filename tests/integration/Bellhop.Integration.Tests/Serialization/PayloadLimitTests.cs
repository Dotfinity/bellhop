using System.Text.Encodings.Web;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Serialization;

public sealed class PayloadLimitTests
{
    private const long _kb = 1024;
    private const long _mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-105")]
    public void Defaults_Are64KbAnd1Mb_InBinaryUnits()
    {
        var options = new BellhopOptions();

        (options.PayloadSoftLimit, options.PayloadHardLimit).Should().Be((65_536L, 1_048_576L));
    }

    [Theory]
    [Trait("Req", "REQ-105")]
    [Trait("Req", "REQ-147")]
    [Trait("Req", "REQ-148")]
    [InlineData(64_000, true, false)]
    [InlineData(65_536, true, false)]
    [InlineData(65_537, true, true)]
    [InlineData(1_000_000, true, true)]
    [InlineData(1_048_576, true, true)]
    [InlineData(1_048_577, false, false)]
    public async Task WithTheDefaults_APayloadIsStoredWarnedOrRejectedBySize(long size, bool stored, bool warned)
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store);

        var outcome = await TryEnqueue(node, size);

        outcome.Should().Be(stored ? Outcome.Stored : Outcome.Rejected);
        (await store.GetJobAsync(Payloads.NthId(1), Ct) is not null).Should().Be(stored);
        node.Logged("PayloadAboveSoftLimit").Should().HaveCount(warned ? 1 : 0);
    }

    [Fact]
    [Trait("Req", "REQ-105")]
    [Trait("Req", "REQ-147")]
    public async Task ConfiguredLimits_AreTheOnesApplied()
    {
        await using (var node = await JobNode.StartAsync(
            new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)),
            configuration: new Dictionary<string, string?> { ["Bellhop:PayloadHardLimit"] = (2 * _mb).ToString(System.Globalization.CultureInfo.InvariantCulture) }))
        {
            (await TryEnqueue(node, 3 * _mb / 2)).Should().Be(Outcome.Stored);
            node.Logged("PayloadAboveSoftLimit").Should().ContainSingle();
        }

        await using (var node = await JobNode.StartAsync(
            new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)),
            configure: bellhop => bellhop.Configure(o => o.PayloadSoftLimit = 128 * _kb)))
        {
            (await TryEnqueue(node, 100 * _kb)).Should().Be(Outcome.Stored);
            node.Logged("PayloadAboveSoftLimit").Should().BeEmpty();
        }
    }

    [Fact]
    [Trait("Req", "REQ-147")]
    public async Task PayloadAboveTheSoftLimit_IsStoredAsTheCallSays_WithOneWarningGivingItsSize()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, clock: JobNode.Start);
        var blob = Payloads.Blob(100 * _kb);

        var enqueued = (await node.Client.EnqueueAsync(blob, ct: Ct)).JobId;
        var scheduled = (await node.Client.ScheduleAsync(blob, JobNode.Start.AddHours(1), ct: Ct)).JobId;
        var delayed = (await node.Client.ScheduleAsync(blob, TimeSpan.FromHours(1), ct: Ct)).JobId;

        (await store.GetJobAsync(enqueued, Ct))!.State.Should().Be(JobState.Enqueued);
        (await store.GetJobAsync(scheduled, Ct))!.State.Should().Be(JobState.Scheduled);
        (await store.GetJobAsync(delayed, Ct))!.State.Should().Be(JobState.Scheduled);

        var warnings = node.Logged("PayloadAboveSoftLimit");
        warnings.Select(w => w.Message).Should().Equal(new[] { enqueued, scheduled, delayed }.Select(id =>
            $"The payload of job {id} (\"BlobJob\") is 102400 bytes, larger than the payload soft limit of 65536 bytes. The job was " +
            "stored; large payloads slow the store down, so keep large data elsewhere and put a reference to it in the job."));
        warnings.Should().AllSatisfy(w => (w.EventId.Id, w.Level).Should().Be((2000, LogLevel.Warning)));
    }

    [Fact]
    [Trait("Req", "REQ-148")]
    public async Task PayloadAboveTheHardLimit_IsRejected_NamingTheSizeAndTheLimit_AndNothingIsStored()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store);

        foreach (var call in EnqueueTests.CreatingCalls(node.Client, null, Payloads.Blob((2 * _mb) + 3)))
        {
            var rejected = (await FluentActions.Awaiting(call).Should().ThrowAsync<JobPayloadTooLargeException>()).Which;
            rejected.Message.Should().Be(
                "The payload of job \"BlobJob\" is 2097155 bytes, larger than the payload hard limit of 1048576 bytes " +
                "(Bellhop:PayloadHardLimit), so nothing was stored. Keep large data elsewhere and put a reference to it in the job.");
            (rejected.JobName, rejected.Size, rejected.Limit).Should().Be(("BlobJob", 2_097_155L, 1_048_576L));
        }

        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
        node.Logged("PayloadAboveSoftLimit").Should().BeEmpty();
        node.Logged("JobCreationFailed").Should().BeEmpty("the caller's mistake is thrown, not logged as a failure");
    }

    [Fact]
    [Trait("Req", "SCN-116")]
    [Trait("Req", "REQ-148")]
    [Trait("Req", "REQ-120")]
    public async Task Scenario_OversizedPayloadIsRejected()
    {
        // Given PayloadHardLimit = 1 MB; the app enqueues a job with a 2 MB payload.
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: bellhop => bellhop.Configure(o => o.PayloadHardLimit = _mb));

        // Enqueueing the 2 MB payload is impossible.
        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(Payloads.Blob(2 * _mb), ct: Ct))
            .Should().ThrowAsync<JobPayloadTooLargeException>().WithMessage("*2097152 bytes*1048576 bytes*");

        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull("no job was created");
    }

    [Fact]
    [Trait("Req", "REQ-105")]
    [Trait("Req", "REQ-147")]
    [Trait("Req", "REQ-148")]
    public async Task SizeIsTheUtf8LengthOfThePayload_NotItsLengthInCharacters()
    {
        // A serializer that writes é as it is: 2 UTF-8 bytes, 1 character.
        var serializer = new SystemTextJsonJobSerializer(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        await using var node = await JobNode.StartAsync(
            new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)),
            configure: bellhop => bellhop.Configure(o => (o.PayloadSoftLimit, o.PayloadHardLimit) = (1000, 1000)).Services.AddSingleton<IJobSerializer>(serializer));

        var fits = new BlobJob(new string('é', 494));
        var tooLarge = new BlobJob(new string('é', 495));

        (await node.Client.EnqueueAsync(fits, ct: Ct)).JobId.Should().NotBeNull("11 + 2 x 494 = 999 bytes");
        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(tooLarge, ct: Ct))
            .Should().ThrowAsync<JobPayloadTooLargeException>().WithMessage("*is 1001 bytes*", "506 characters but 1001 bytes");
    }

    [Fact]
    [Trait("Req", "REQ-105")]
    [Trait("Req", "REQ-147")]
    [Trait("Req", "REQ-148")]
    public async Task OverRandomSizesAroundBothLimits_AJobIsStoredExactlyWhenNotAboveTheHardLimit_AndWarnedExactlyWhenStoredAboveTheSoftLimit()
    {
        const long soft = 2 * _kb;
        const long hard = 8 * _kb;
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store,
            clock: JobNode.Start,
            configure: bellhop => bellhop.Configure(o => (o.PayloadSoftLimit, o.PayloadHardLimit) = (soft, hard)));
        var stored = 0L;

        await RandomCases.ForAllAsync(300, async random =>
        {
            var size = random.Next(4) switch
            {
                0 => soft + random.Next(-3, 4),
                1 => hard + random.Next(-3, 4),
                _ => random.Next(11, (int)(2 * hard)),
            };
            var warningsBefore = node.Logged("PayloadAboveSoftLimit").Count;
            var failure = (Exception?)null;
            JobId? id = null;
            try
            {
                id = (await random.Pick(EnqueueTests.CreatingCalls(node.Client, null, Payloads.Blob(size)).ToList())()).JobId;
            }
            catch (JobPayloadTooLargeException exception)
            {
                failure = exception;
            }

            (id is not null).Should().Be(size <= hard, $"a {size}-byte payload against a {hard}-byte hard limit");
            if (id is not null)
            {
                stored++;
                id.Should().Be(Payloads.NthId(stored));
            }

            (await store.GetJobAsync(Payloads.NthId(stored + 1), Ct)).Should().BeNull("only the stored jobs exist");
            var warnings = node.Logged("PayloadAboveSoftLimit").Skip(warningsBefore).ToList();
            warnings.Should().HaveCount(id is not null && size > soft ? 1 : 0, $"a {size}-byte payload against a {soft}-byte soft limit");
            if (warnings.Count == 1)
            {
                warnings[0].Message.Should().Contain($"is {size} bytes").And.Contain(id!.Value);
            }

            failure?.Message.Should().Contain($"is {size} bytes").And.Contain($"{hard} bytes");
        });
    }

    [Theory]
    [Trait("Req", "REQ-105")]
    [InlineData("0", null, "Bellhop:PayloadSoftLimit is 0; it must be at least 1.*")]
    [InlineData(null, "-1", "Bellhop:PayloadHardLimit is -1; it must be at least 1.*")]
    [InlineData("2048", "1024", "Bellhop:PayloadSoftLimit is 2048; it must not be larger than Bellhop:PayloadHardLimit, which is 1024.*")]
    public async Task InvalidLimits_FailTheHostsStart(string? soft, string? hard, string message)
    {
        var configuration = new Dictionary<string, string?>();
        if (soft is not null)
        {
            configuration["Bellhop:PayloadSoftLimit"] = soft;
        }

        if (hard is not null)
        {
            configuration["Bellhop:PayloadHardLimit"] = hard;
        }

        using var host = HostingTesting.Build(bellhop => bellhop.AddClient(), configuration);

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
        host.Node().Store.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-105")]
    public async Task EqualLimits_AreValid_AndNoPayloadIsWarnedAbout()
    {
        await using var node = await JobNode.StartAsync(
            new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)),
            configure: bellhop => bellhop.Configure(o => (o.PayloadSoftLimit, o.PayloadHardLimit) = (_kb, _kb)));

        (await TryEnqueue(node, _kb)).Should().Be(Outcome.Stored);
        (await TryEnqueue(node, _kb + 1)).Should().Be(Outcome.Rejected);
        node.Logged("PayloadAboveSoftLimit").Should().BeEmpty();
    }

    private static async Task<Outcome> TryEnqueue(JobNode node, long size)
    {
        try
        {
            await node.Client.EnqueueAsync(Payloads.Blob(size), ct: Ct);
            return Outcome.Stored;
        }
        catch (JobPayloadTooLargeException)
        {
            return Outcome.Rejected;
        }
    }

    private enum Outcome
    {
        Stored,
        Rejected,
    }
}

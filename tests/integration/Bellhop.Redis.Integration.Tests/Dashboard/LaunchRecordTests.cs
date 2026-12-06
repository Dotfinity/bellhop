using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Dashboard;

/// <summary>
/// The dashboard launches as docs/redis-key-layout.md lays them out: each the member of one sorted set, its id, a colon
/// and its packed record, scored by an id from the namespace's counter, with the calling node's time in whole
/// microseconds; a record is one script that adds and prunes, and the list one ZRANGE, with no TIME.
/// </summary>
public sealed class LaunchRecordTests(RedisServer server) : RedisTest(server)
{
    // A launch time finer than a microsecond: the store keeps it to the microsecond.
    private static readonly DateTimeOffset _launchedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(2)).AddTicks(1_234_567);

    [Fact]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-56")]
    public async Task RecordedLaunch_IsTheDocumentedMemberScoredByItsId_WithTheCallersTimeInWholeMicroseconds_AndColonsKeptInItsTexts()
    {
        var store = Scope.CreateStore();
        var job = (await store.CreateJobAsync(new NewJob("Report: weekly", "{}", "default"), "client", Ct)).JobId;

        var first = await store.RecordLaunchAsync(Launch(LaunchKind.Schedule, job, null, "basic:ops"), keep: 10, Ct);
        var second = await store.RecordLaunchAsync(Launch(LaunchKind.Recurring, null, "weekly:report", "apikey:ci"), keep: 10, Ct);

        (first, second).Should().Be((1L, 2L), "ids come from the namespace's counter");
        var admin = Server.AdminDatabase;
        ((string?)await admin.StringGetAsync(store.Keys.LaunchSequence)).Should().Be("2");
        var time = (_launchedAt.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerMicrosecond;
        var members = await admin.SortedSetRangeByRankWithScoresAsync(store.Keys.Launches);
        members.Select(m => ((string?)m.Element, m.Score)).Should().Equal(
            ($"1:1:116:{time}19:{job.Value}~14:Report: weekly9:basic:ops", 1d),
            ($"2:1:216:{time}~13:weekly:report14:Report: weekly9:apikey:ci", 2d));

        var listed = await store.GetLaunchesAsync(10, Ct);
        listed.Select(l => (l.Id, l.Kind, l.JobId, l.RecurringJobName, l.JobName, l.LaunchedBy)).Should().Equal(
            (2L, LaunchKind.Recurring, (JobId?)null, "weekly:report", "Report: weekly", "apikey:ci"),
            (1L, LaunchKind.Schedule, job, (string?)null, "Report: weekly", "basic:ops"));
        listed.Should().OnlyContain(l => l.LaunchedAt == _launchedAt.AddTicks(-7) && l.LaunchedAt.Offset == TimeSpan.Zero, "a part finer than a microsecond is dropped");
    }

    [Fact]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-59")]
    public async Task Record_IsOneScriptThatAddsAndPrunes_AndTheList_OneZrangeWithNoTimeAndNoScript()
    {
        var store = Scope.CreateStore();
        for (var i = 0; i < 3; i++)
        {
            await store.RecordLaunchAsync(Launch(LaunchKind.Recurring, null, $"recurring-{i}", "operator"), keep: 10, Ct);
        }

        var record = await CallRecording.RecordAsync(Scope, () => store.RecordLaunchAsync(Launch(LaunchKind.Recurring, null, "kept", "operator"), keep: 2, Ct));
        var list = CallRecording.Sent(await CallRecording.RecordAsync(Scope, () => store.GetLaunchesAsync(10, Ct)));

        CallRecording.ScriptCalls(CallRecording.Sent(record)).Should().Equal(["record-launch"]);
        record.Where(l => l.Line.IsLua).Select(l => l.Line.Command).Should().Equal("INCR", "ZADD", "ZRANGE", "ZREMRANGEBYSCORE");
        list.Select(l => l.Command).Should().Equal(["ZRANGE"]);
        list[0].Arguments.Skip(1).Should().Equal(store.Keys.Launches.ToString(), "+inf", "-inf", "BYSCORE", "REV", "LIMIT", "0", "10");
        (await store.GetLaunchesAsync(10, Ct)).Select(l => (l.Id, l.RecurringJobName)).Should().Equal((4L, "kept"), (3L, "recurring-2"));
    }

    [Fact]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "TECH-56")]
    public async Task ALaunchOfAKindThisVersionDoesNotKnow_IsReadWithItsNumber()
    {
        var store = Scope.CreateStore();
        await store.RecordLaunchAsync(Launch(LaunchKind.Recurring, null, "weekly", "operator"), keep: 10, Ct);
        var admin = Server.AdminDatabase;
        var member = (await admin.SortedSetRangeByRankAsync(store.Keys.Launches)).Single().ToString();
        member.Should().StartWith("1:1:2", "the record's first part is its kind, 2 for Recurring");

        // As a newer version would record a kind of its own.
        await admin.SortedSetRemoveAsync(store.Keys.Launches, member);
        await admin.SortedSetAddAsync(store.Keys.Launches, "1:1:7" + member["1:1:2".Length..], 1);
        var listed = (await store.GetLaunchesAsync(10, Ct)).Should().ContainSingle().Subject;

        (listed.Id, listed.Kind, listed.RecurringJobName, listed.LaunchedBy).Should().Be((1L, (LaunchKind)7, "weekly", "operator"));
    }

    private static NewLaunch Launch(LaunchKind kind, JobId? job, string? recurringJobName, string launchedBy) => new()
    {
        Kind = kind,
        JobName = "Report: weekly",
        JobId = job,
        RecurringJobName = recurringJobName,
        LaunchedBy = launchedBy,
        LaunchedAt = _launchedAt,
    };
}

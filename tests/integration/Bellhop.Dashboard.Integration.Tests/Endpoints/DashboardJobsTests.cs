using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// <c>GET {path}/api/jobs</c> and <c>GET {path}/api/jobs/{id}</c> over the in-memory store: each filter and the property
/// run of the jobs list, each field of the job detail, its captured log and progress included (the checks are shared
/// with the PostgreSQL store's tests, see <see cref="JobsApiChecks"/>), every refused query, a store that cannot be read,
/// a job lost between the detail's reads, a read this dashboard cannot show, and a read underway when the host stops.
/// </summary>
public sealed class DashboardJobsTests
{
    private const string _writeFailed = "The dashboard could not show what the store returned; see the server's log.";
    private const string _stopping = "The host is stopping.";

    /// <summary>A state no version of Bellhop has, as a newer node or another store could still write.</summary>
    private const JobState _unknownState = (JobState)99;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-308")]
    public Task EachState_UnroutableIncluded_ListsExactlyTheJobsInIt() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.EachState_UnroutableIncluded_ListsExactlyTheJobsInItAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-92")]
    public Task EachListedJob_IsSummarisedAsTheStoreHoldsIt() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.EachListedJob_IsSummarisedAsTheStoreHoldsItAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    public Task Name_ListsExactlyTheJobsOfThatName_AndQueue_ExactlyTheJobsInIt() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.Name_ListsExactlyTheJobsOfThatName_AndQueue_ExactlyTheJobsInItAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    public Task TheNameOrAnAliasOfARegisteredType_ListsTheJobsStoredUnderEachOfItsNames() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.TheNameOrAnAliasOfARegisteredType_ListsTheJobsStoredUnderEachOfItsNamesAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public Task TagAndCorrelationId_ListExactlyTheJobsTheIndexReturnsForThem() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.TagAndCorrelationId_ListExactlyTheJobsTheIndexReturnsForThemAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    public Task TheTimeRange_ShowsAJobWhenItHoldsItsCreationTime_AtBothEdges() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.TheTimeRange_ShowsAJobWhenItHoldsItsCreationTime_AtBothEdgesAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    public Task AFilterMatchingNoJob_IsAnEmptyList_NotAnError() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.AFilterMatchingNoJob_IsAnEmptyList_NotAnErrorAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public Task EveryFilterGiven_MustMatch() => MemoryJobsApi.RunAsync(JobsApiChecks.EveryFilterGiven_MustMatchAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-92")]
    public Task Paging_ListsEachJobOnce_NewestFirst_AndTheLastPageGivesNoNext() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.Paging_ListsEachJobOnce_NewestFirst_AndTheLastPageGivesNoNextAsync);

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public Task ForGeneratedJobs_EachSingleFilter_ListsTheJobsTheStoresDataMatches() =>
        RandomCases.ForAllAsync(8, random => MemoryJobsApi.RunAsync(api => JobsApiChecks.ForGeneratedJobs_EachSingleFilter_ListsTheJobsTheStoresDataMatchesAsync(api, random)));

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "NFR-41")]
    public Task TheDetail_ShowsThePayloadTimelineAttemptsParametersTraceParentAndChildren() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.TheDetail_ShowsThePayloadTimelineAttemptsParametersTraceParentAndChildrenAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    public Task AnAttemptEndedByLeaseExpiry_IsInterrupted_DistinctFromOneThatFailed() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.AnAttemptEndedByLeaseExpiry_IsInterrupted_DistinctFromOneThatFailedAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    public Task AShutdownRelease_IsReleasedAtShutdown_AndTheNextAttemptReusesItsNumber_AndARequeueStartsAgain() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.AShutdownRelease_IsReleasedAtShutdown_AndTheNextAttemptReusesItsNumber_AndARequeueStartsAgainAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    public Task AJobWithoutParametersParentChildrenOrTrace_ShowsTheRest() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.AJobWithoutParametersParentChildrenOrTrace_ShowsTheRestAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    public Task FiftyChildrenAreListed_AndTheFiftyFirstOnlySaysMoreFollow() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.FiftyChildrenAreListed_AndTheFiftyFirstOnlySaysMoreFollowAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    public Task AnUnknownMalformedOrDeletedId_Is404WithTheSameDetail() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.AnUnknownMalformedOrDeletedId_Is404WithTheSameDetailAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-92")]
    public Task TheDetail_ShowsEveryAttemptsLogLinesInOrder_TheTruncationMark_AndTheLatestProgress() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.TheDetail_ShowsEveryAttemptsLogLinesInOrder_TheTruncationMark_AndTheLatestProgressAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    public Task AJobWithoutLogOrProgress_ShowsNoProgress_AndAnEmptyUntruncatedLog() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.AJobWithoutLogOrProgress_ShowsNoProgress_AndAnEmptyUntruncatedLogAsync);

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-166")]
    public Task AProgressWithoutAMessage_ShowsANullMessage_AndEachFractionExactly() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.AProgressWithoutAMessage_ShowsANullMessage_AndEachFractionExactlyAsync);

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-92")]
    public Task EverySummary_ShowsOnlyTheProgressFraction_AndNullWithout_WhileTheDetailShowsItsWholeReportOnce() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.EverySummary_ShowsOnlyTheProgressFraction_AndNullWithout_WhileTheDetailShowsItsWholeReportOnceAsync);

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-309")]
    public Task TheJobStream_OfAnUnknownMalformedOrDeletedId_AnswersExactlyAsTheDetail_BeforeAnyStreamByte() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.TheJobStream_OfAnUnknownMalformedOrDeletedId_AnswersExactlyAsTheDetail_BeforeAnyStreamByteAsync);

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-89")]
    public Task TheJobStream_SendsTheJobThenEveryLine_ThenOnlyWhatChanged_AndEndsWhenTheJobIsDeleted() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.TheJobStream_SendsTheJobThenEveryLine_ThenOnlyWhatChanged_AndEndsWhenTheJobIsDeletedAsync);

    [Fact]
    [Trait("Req", "REQ-317")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "TECH-92")]
    public Task TheDetail_ShowsEachJobsConditionParentAndBatch_AndNoJobItIsNotRelatedTo() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.TheDetail_ShowsEachJobsConditionParentAndBatch_AndNoJobItIsNotRelatedToAsync);

    [Fact]
    [Trait("Req", "REQ-317")]
    [Trait("Req", "REQ-315")]
    public Task TheJobStream_ResendsTheJob_WhenItsParentAChildOrItsBatchChangesState() =>
        MemoryJobsApi.RunAsync(JobsApiChecks.TheJobStream_ResendsTheJob_WhenItsParentAChildOrItsBatchChangesStateAsync);

    /// <summary>Where a summary's fraction no report can make is read, and the fraction.</summary>
    public static TheoryData<string, double> UnshownSummaryFractions => new()
    {
        { "a listed job's", 1.0000001 },
        { "a listed job's", -0.0000001 },
        { "a listed job's", double.NaN },
        { "a listed job's", double.PositiveInfinity },
        { "a listed job's", double.NegativeInfinity },
        { "a child's", 1.0000001 },
        { "a child's", -0.0000001 },
        { "a child's", double.NaN },
        { "a child's", double.PositiveInfinity },
    };

    [Theory]
    [MemberData(nameof(UnshownSummaryFractions))]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-309")]
    public async Task ASummarysFractionNoReportCanMake_Answers500PointingToTheLog_AndIsLoggedOnceAsAnError_NotAsAStoreFailure(string where, double fraction)
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var id = await app.InStateAsync(JobState.Enqueued);
        await app.Memory.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: id), "client", Ct);
        app.Store.ChangeSummaries = jobs => [.. jobs.Select(j => WithProgress(j, fraction))];

        (await ProblemAsync(app, where == "a child's" ? "jobs/" + id.Value : "jobs", HttpStatusCode.InternalServerError)).Should().Be(_writeFailed);

        var error = app.App.Logged("DashboardJobsWriteFailed").Should().ContainSingle().Subject;
        (error.EventId.Id, error.Level).Should().Be((3011, LogLevel.Error));
        error.Exception.Should().BeOfType<ArgumentOutOfRangeException>("the log carries what could not be written");
        app.App.Logged("DashboardJobsReadFailed").Should().BeEmpty("the store was read");
        app.App.Logged("DashboardJobsReadStillFailing").Should().BeEmpty("the store was read");

        app.Store.ChangeSummaries = jobs => [.. jobs.Select(j => WithProgress(j, 1))];
        (await AnswerAsync(app, "jobs")).Status.Should().Be(HttpStatusCode.OK, "a fraction of exactly 1 is one a report makes");
        app.Store.ChangeSummaries = jobs => [.. jobs.Select(j => WithProgress(j, 0))];
        (await AnswerAsync(app, "jobs/" + id.Value)).Status.Should().Be(HttpStatusCode.OK, "and so is 0");
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-165")]
    public async Task ALogReadThatFindsTheJobGone_Answers404ExactlyAsForAnUnknownId()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var id = await app.InStateAsync(JobState.Enqueued);
        var unknown = await AnswerAsync(app, "jobs/0000000000000999999");
        var logReads = 0;

        // As a store answers when the job is deleted or removed by retention after its history was read.
        app.Store.ChangeLog = _ =>
        {
            Interlocked.Increment(ref logReads);
            return null;
        };
        var gone = await AnswerAsync(app, "jobs/" + id.Value);

        unknown.Status.Should().Be(HttpStatusCode.NotFound);
        unknown.Body.Should().Contain(JobsApiChecks.UnknownJob);
        gone.Should().Be(unknown, "a job lost between the reads is answered as one never stored");
        logReads.Should().Be(1, "the job and its history were found, so the log was read");
        app.App.Logged("DashboardJobsReadFailed").Should().BeEmpty("no store read failed");
        app.App.Logged("DashboardJobsWriteFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "NFR-41")]
    public async Task AStoreFailureOnTheLogRead_Answers503WithoutItsDetails_AndIsLoggedAsAFailedRead()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var id = await app.InStateAsync(JobState.Enqueued);
        app.Store.LogReadFailure = new InvalidOperationException("The store at db-host-7 is down.");

        var failed = await AnswerAsync(app, "jobs/" + id.Value);

        failed.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
        failed.MediaType.Should().Be("application/problem+json");
        Detail(failed.Body).Should().Be("The store could not be read.");
        failed.Body.Should().NotContain("db-host-7", "the answer carries no store details");
        var warning = app.App.Logged("DashboardJobsReadFailed").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level).Should().Be((3008, LogLevel.Warning));
        warning.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("db-host-7", "the exception goes to the log");
        app.App.Logged("DashboardJobsWriteFailed").Should().BeEmpty();

        app.Store.LogReadFailure = null;
        (await AnswerAsync(app, "jobs/" + id.Value)).Status.Should().Be(HttpStatusCode.OK);
        app.App.Logged("DashboardJobsReadRecovered").Should().ContainSingle("the failed log read counts in the streak that ended");
    }

    /// <summary>Each value of a job's log or progress this dashboard has no name for or cannot show.</summary>
    public static TheoryData<string> UnshownLogAndProgressValues =>
    [
        "a line's level None", "a line's undefined level", "a fraction above 1", "a fraction below 0", "a NaN fraction", "an infinite fraction",
    ];

    [Theory]
    [MemberData(nameof(UnshownLogAndProgressValues))]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    public async Task ALogOrProgressValueTheDashboardCannotShow_Answers500PointingToTheLog_AndIsLoggedOnceAsAnError_NotAsAStoreFailure(string unshown)
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var id = await app.InStateAsync(JobState.Enqueued);
        switch (unshown)
        {
            case "a line's level None":
                app.Store.ChangeLog = _ => LogWith(LogLevel.None);
                break;
            case "a line's undefined level":
                app.Store.ChangeLog = _ => LogWith((LogLevel)42);
                break;
            default:
                var fraction = unshown switch
                {
                    "a fraction above 1" => 1.0000001,
                    "a fraction below 0" => -0.0000001,
                    "a NaN fraction" => double.NaN,
                    _ => double.PositiveInfinity,
                };
                app.Store.ChangeJob = job => WithProgress(job, fraction);
                break;
        }

        (await ProblemAsync(app, "jobs/" + id.Value, HttpStatusCode.InternalServerError)).Should().Be(_writeFailed);

        var error = app.App.Logged("DashboardJobsWriteFailed").Should().ContainSingle().Subject;
        (error.EventId.Id, error.Level).Should().Be((3011, LogLevel.Error));
        error.Exception.Should().BeOfType<ArgumentOutOfRangeException>("the log carries what could not be written");
        app.App.Logged("DashboardJobsReadFailed").Should().BeEmpty("the store was read");
        app.App.Logged("DashboardJobsReadStillFailing").Should().BeEmpty("the store was read");
    }

    /// <summary>A refused query: the query string, the text sent that the answer must not echo, and the parameter it names.</summary>
    public static TheoryData<string, string, string> RefusedQueries => new()
    {
        { "search=zzq-needle", "zzq-needle", "takes only" },
        { "q=zzq-needle", "zzq-needle", "takes only" },
        { "payload=zzq-needle", "zzq-needle", "takes only" },
        { "State=enqueued", "State", "takes only" },
        { "=zzq-needle", "zzq-needle", "takes only" },
        { "queue=zzq-a&queue=zzq-b", "zzq-", "queue" },
        { "state=zzq-state", "zzq-state", "state" },
        { "state=Enqueued", "Enqueued", "state" },
        { "name=%20zzq-name", "zzq-name", "name" },
        { "name=" + new string('z', NewJob.MaxNameLength + 1), new string('z', NewJob.MaxNameLength + 1), "name" },
        { "queue=zzq-queue%20", "zzq-queue", "queue" },
        { "tag=zzq-tag%00", "zzq-tag", "tag" },
        { "tag=" + new string('t', IJobIndex.MaxValueLength + 1), new string('t', IJobIndex.MaxValueLength + 1), "tag" },
        { "correlationId=zzq-c%00", "zzq-c", "correlationId" },
        { "parent=ZZQ-PARENT", "ZZQ-PARENT", "parent" },
        { "after=ZZQ-AFTER", "ZZQ-AFTER", "after" },
        { "after=" + new string('1', JobId.MaxLength + 1), new string('1', JobId.MaxLength + 1), "after" },
        { "from=2025-01-02T03:04:05", "2025-01-02", "from" },
        { "from=zzq-from", "zzq-from", "from" },
        { "before=2025-01-02%2003:04:05Z", "2025-01-02", "before" },
        { "from=2025-01-02T03:04:05Z&before=2025-01-02T03:04:05Z", "2025-01-02", "from is not earlier" },
        { "from=2025-01-02T03:04:06Z&before=2025-01-02T03:04:05Z", "2025-01-02", "from is not earlier" },
        { "limit=0000", "0000", "limit" },
        { "limit=101", "101", "limit" },
        { "limit=-5", "-5", "limit" },
        { "limit=%2B5", "+5", "limit" },
        { "limit=2.5", "2.5", "limit" },
        { "limit=zzq", "zzq", "limit" },
    };

    [Theory]
    [MemberData(nameof(RefusedQueries))]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "NFR-41")]
    public async Task ARefusedQuery_Is400_NamingTheParameter_WithoutEchoingWhatWasSent(string query, string sent, string names)
    {
        await using var api = await MemoryJobsApi.StartAsync();

        var detail = await api.ProblemAsync("jobs?" + query, HttpStatusCode.BadRequest);

        detail.Should().Contain(names);
        detail.Should().NotContain(sent, "the answer never quotes what was sent");
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    public async Task NoFreeTextSearchOverPayloads_IsOffered()
    {
        await using var api = await MemoryJobsApi.StartAsync();
        await api.Store.CreateJobAsync(new NewJob("PlainJob", "{\"customer\":\"acme\"}", "default"), "client", Ct);

        foreach (var parameter in new[] { "search", "q", "query", "text", "payload", "contains" })
        {
            (await api.ProblemAsync($"jobs?{parameter}=acme", HttpStatusCode.BadRequest)).Should().Contain("takes only", parameter);
        }

        foreach (var (parameter, value) in new[] { ("name", "acme"), ("queue", "acme"), ("tag", "acme"), ("correlationId", "acme") })
        {
            JobsApi.Ids(await api.ListAsync($"{parameter}={value}")).Should().BeEmpty("{0} does not search the payload", parameter);
        }
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-92")]
    public async Task AnEmptyValue_IsNoFilter_AndLimitsFromOneToAHundredAreTaken()
    {
        await using var api = await MemoryJobsApi.StartAsync();
        var ids = new List<string>();
        for (var i = 0; i < 101; i++)
        {
            ids.Add((await api.Jobs.CreateAsync()).Value);
        }

        ids.Reverse();

        JobsApi.Ids(await api.ListAsync("state=&name=&queue=&tag=&correlationId=&parent=&from=&before=&after=&limit=")).Should().Equal(ids[..50]);
        JobsApi.Ids(await api.ListAsync("limit=1")).Should().Equal(ids[..1]);
        JobsApi.Ids(await api.ListAsync("limit=100")).Should().Equal(ids[..100]);
        JobsApi.Ids(await api.ListAsync("limit=0100")).Should().Equal(ids[..100], "a leading zero is still a whole number");
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "NFR-41")]
    public async Task AStoreThatCannotBeRead_Answers503_LogsAWarningOnceThenDebug_AndRecoveryOnce()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var id = await app.InStateAsync(JobState.Enqueued);
        app.Store.ReadFailure = new InvalidOperationException("The store at db-host-7 is down.");

        foreach (var path in new[] { "jobs", "jobs/" + id.Value, "jobs?state=failed" })
        {
            var detail = await ProblemAsync(app, path, HttpStatusCode.ServiceUnavailable);

            detail.Should().Be("The store could not be read.");
            app.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        var warning = app.App.Logged("DashboardJobsReadFailed").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level).Should().Be((3008, LogLevel.Warning));
        warning.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("db-host-7", "the exception goes to the log");
        var debug = app.App.Logged("DashboardJobsReadStillFailing");
        debug.Should().HaveCount(2).And.AllSatisfy(e => (e.EventId.Id, e.Level).Should().Be((3009, LogLevel.Debug)));
        app.App.Logged("DashboardJobsReadRecovered").Should().BeEmpty();

        app.Store.ReadFailure = null;
        (await app.App.GetAsync(TestApp.Path + "/api/jobs/" + id.Value)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.App.GetAsync(TestApp.Path + "/api/jobs")).StatusCode.Should().Be(HttpStatusCode.OK);

        var recovered = app.App.Logged("DashboardJobsReadRecovered").Should().ContainSingle().Subject;
        (recovered.EventId.Id, recovered.Level).Should().Be((3010, LogLevel.Information));
        recovered.Message.Should().Contain("3 failed reads");
        app.App.Logged("DashboardJobsReadFailed").Should().ContainSingle("nothing failed after the recovery");
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    public async Task AStoreThatStaysDown_IsWarnedAboutAgainOnceAMinute()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        app.Store.ReadFailure = new InvalidOperationException("The store is down.");

        for (var i = 0; i < 125; i++)
        {
            (await app.App.GetAsync(TestApp.Path + "/api/jobs")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            app.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        app.App.Logged("DashboardJobsReadFailed").Should().HaveCount(3, "at 0 s, 60 s and 120 s");
        app.App.Logged("DashboardJobsReadStillFailing").Should().HaveCount(122);
        app.App.Logged("DashboardOverviewReadFailed").Should().BeEmpty("the overview's streak is its own");
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-309")]
    public async Task WhileTheNodeIsNotRunning_BothAnswer503_AndAMalformedIdStill404()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var id = await app.InStateAsync(JobState.Enqueued);
        app.App.App.Services.GetRequiredService<NodeStore>().StartFailed();

        (await ProblemAsync(app, "jobs", HttpStatusCode.ServiceUnavailable)).Should().Be("The Bellhop node is not running.");
        (await ProblemAsync(app, "jobs/" + id.Value, HttpStatusCode.ServiceUnavailable)).Should().Be("The Bellhop node is not running.");
        (await ProblemAsync(app, "jobs/ABC", HttpStatusCode.NotFound)).Should().Be(JobsApiChecks.UnknownJob, "a malformed id names no job, store or not");
        (await ProblemAsync(app, "jobs?limit=0", HttpStatusCode.BadRequest)).Should().Contain("limit");
        app.Store.JobReads.Should().Be(0, "nothing reached the store");
        app.App.Logged("DashboardJobsReadFailed").Should().BeEmpty("no store read failed");
    }

    /// <summary>Each place a value of the store's can be one this dashboard has no name for.</summary>
    public static TheoryData<string> UnknownValues =>
    [
        "a listed job's state", "the job's state", "a transition's reason", "an attempt's detachment", "a child's state",
        "the job's continuation condition", "its batch's state",
    ];

    [Theory]
    [MemberData(nameof(UnknownValues))]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-317")]
    public async Task AValueTheDashboardHasNoNameFor_Answers500PointingToTheLog_AndIsLoggedOnceAsAnError_NotAsAStoreFailure(string unknown)
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var id = await app.InStateAsync(JobState.Enqueued);
        await app.Memory.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: id), "client", Ct);
        var path = "jobs/" + id.Value;
        switch (unknown)
        {
            case "a listed job's state":
                app.Store.ChangeSummaries = WithUnknownStates;
                path = "jobs";
                break;
            case "the job's state":
                app.Store.ChangeJob = WithUnknownState;
                break;
            case "a transition's reason":
                app.Store.ChangeHistory = history => [.. history, Transition(JobState.Enqueued, (JobTransitionReason)99, null)];
                break;
            case "an attempt's detachment":
                app.Store.ChangeHistory = history => [.. history, Transition(JobState.Processing, JobTransitionReason.Claimed, (AttemptDetachment)99)];
                break;
            case "the job's continuation condition":
                app.Store.ChangeJob = job => Related(job, (ContinuationCondition)99, null);
                break;
            case "its batch's state":
                app.Store.ChangeJob = job => Related(job, null, "batch-1");
                app.Store.ChangeBatch = (batchId, _) => new BatchInfo { Id = batchId, Name = "nightly", State = (BatchState)99, CreatedAt = OverviewApp.Start, MemberCount = 1 };
                break;
            default:
                app.Store.ChangeSummaries = WithUnknownStates;
                break;
        }

        (await ProblemAsync(app, path, HttpStatusCode.InternalServerError)).Should().Be(_writeFailed);

        var error = app.App.Logged("DashboardJobsWriteFailed").Should().ContainSingle().Subject;
        (error.EventId.Id, error.Level).Should().Be((3011, LogLevel.Error));
        error.Exception.Should().BeOfType<ArgumentOutOfRangeException>("the log carries what could not be written");
        app.App.Logged("DashboardJobsReadFailed").Should().BeEmpty("the store was read");
        app.App.Logged("DashboardJobsReadStillFailing").Should().BeEmpty("the store was read");
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-309")]
    public async Task AReadUnderwayWhenTheHostStartsStopping_Answers503_AndIsNotLoggedAsAStoreFailure()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var id = await app.InStateAsync(JobState.Enqueued);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Store.HoldReads = hold.Task;
        try
        {
            var reads = app.Store.JobReads;
            var list = ProblemAsync(app, "jobs", HttpStatusCode.ServiceUnavailable);
            var detail = ProblemAsync(app, "jobs/" + id.Value, HttpStatusCode.ServiceUnavailable);
            await Eventually.Async(() => app.Store.JobReads - reads == 2, "both reads wait in the store");

            app.App.App.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

            // Bounded, so a read the stopping host does not end fails the test instead of hanging it.
            (await list.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Should().Be(_stopping);
            (await detail.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Should().Be(_stopping);
        }
        finally
        {
            hold.TrySetResult();
        }

        app.App.Logged("DashboardJobsReadFailed").Should().BeEmpty("a stopping host is no store failure");
        app.App.Logged("DashboardJobsReadStillFailing").Should().BeEmpty("a stopping host is no store failure");
        app.App.Logged("DashboardJobsWriteFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    public async Task AnOffsetSentWithItsPlusAsPercent2B_IsTheSameInstantAsZ_AndABarePlus_Is400SayingToSendPercent2B()
    {
        await using var api = await MemoryJobsApi.StartAsync();
        var from = JobNode.Start.AddHours(1);
        var justBefore = await api.Jobs.CreateAsync(createdAt: from - TimeSpan.FromMicroseconds(1));
        var atFrom = await api.Jobs.CreateAsync(createdAt: from);
        var later = await api.Jobs.CreateAsync(createdAt: from.AddMinutes(1));

        JobsApi.Ids(await api.ListAsync("from=2026-11-10T10:00:00Z")).Should().Equal([later.Value, atFrom.Value]);
        JobsApi.Ids(await api.ListAsync("from=2026-11-10T11:00:00%2B01:00")).Should().Equal([later.Value, atFrom.Value], "10:00 Z and 11:00 +01:00 are one instant");
        JobsApi.Ids(await api.ListAsync("before=2026-11-10T11:01:00%2B01:00")).Should().Equal([atFrom.Value, justBefore.Value], "before is exclusive at any offset");

        foreach (var parameter in new[] { "from", "before" })
        {
            // A bare + in a query string is a space.
            var detail = await api.ProblemAsync($"jobs?{parameter}=2026-11-10T11:00:00+01:00", HttpStatusCode.BadRequest);

            detail.Should().Contain(parameter).And.Contain("%2B", "the answer says how to send the +");
            detail.Should().NotContain("2026-11-10", "the answer never quotes what was sent");
        }
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    public async Task TheTimeParameters_AreDocumentedToSendAPlusInAnOffsetAsPercent2B()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var document = await Json.ReadAsync(await app.App.GetAsync(TestApp.Path + "/api/openapi.json"));
        var parameters = document.GetProperty("paths").GetProperty("/jobs").GetProperty("get").GetProperty("parameters").EnumerateArray()
            .ToDictionary(p => p.GetProperty("name").GetString()!, p => p.GetProperty("description").GetString()!);

        parameters["from"].Should().Contain("%2B");
        parameters["before"].Should().Contain("%2B");
    }

    [Fact]
    [Trait("Req", "TECH-92")]
    public async Task EachErrorTheJobsOperationsAnswer_IsDocumentedForThem_AsAProblem()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var document = await Json.ReadAsync(await app.App.GetAsync(TestApp.Path + "/api/openapi.json"));
        var problem = document.GetProperty("components").GetProperty("schemas").GetProperty("Problem");
        var required = problem.GetProperty("required").EnumerateArray().Select(p => p.GetString()).ToList();
        var properties = problem.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToList();
        var answered = new List<(string Operation, string Path, HttpStatusCode Status)>
        {
            ("/jobs", "jobs?limit=0", HttpStatusCode.BadRequest),
            ("/jobs/{id}", "jobs/ABC", HttpStatusCode.NotFound),
            ("/jobs/{id}", "jobs/9999999999999999999", HttpStatusCode.NotFound),
        };

        foreach (var (operation, path, status) in answered)
        {
            await ShouldBeDocumentedAsync(operation, path, status);
        }

        var id = await app.InStateAsync(JobState.Enqueued);
        app.Store.ChangeSummaries = WithUnknownStates;
        await ShouldBeDocumentedAsync("/jobs", "jobs", HttpStatusCode.InternalServerError);
        app.Store.ChangeSummaries = null;
        app.Store.ChangeJob = WithUnknownState;
        await ShouldBeDocumentedAsync("/jobs/{id}", "jobs/" + id.Value, HttpStatusCode.InternalServerError);
        app.Store.ChangeJob = null;

        app.Store.ReadFailure = new InvalidOperationException("The store is down.");
        await ShouldBeDocumentedAsync("/jobs", "jobs", HttpStatusCode.ServiceUnavailable);
        await ShouldBeDocumentedAsync("/jobs/{id}", "jobs/0000000000000000001", HttpStatusCode.ServiceUnavailable);

        async Task ShouldBeDocumentedAsync(string operation, string path, HttpStatusCode status)
        {
            using var response = await app.App.GetAsync(TestApp.Path + "/api/" + path);
            response.StatusCode.Should().Be(status, path);
            var responses = document.GetProperty("paths").GetProperty(operation).GetProperty("get").GetProperty("responses");
            responses.TryGetProperty(((int)status).ToString(CultureInfo.InvariantCulture), out _)
                .Should().BeTrue("{0} documents the {1} that {2} answers", operation, (int)status, path);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            body.RootElement.EnumerateObject().Select(p => p.Name).Should().Contain(required, path).And.BeSubsetOf(properties, path);
        }
    }

    private static IReadOnlyList<JobSummary> WithUnknownStates(IReadOnlyList<JobSummary> jobs) =>
    [
        .. jobs.Select(j => new JobSummary { Id = j.Id, Name = j.Name, State = _unknownState, Queue = j.Queue, CreatedAt = j.CreatedAt }),
    ];

    private static JobInfo WithUnknownState(JobInfo job) =>
        new() { Id = job.Id, Name = job.Name, State = _unknownState, Queue = job.Queue, Payload = job.Payload, CreatedAt = job.CreatedAt };

    private static JobInfo Related(JobInfo job, ContinuationCondition? condition, string? batchId) => new()
    {
        Id = job.Id,
        Name = job.Name,
        State = job.State,
        Queue = job.Queue,
        Payload = job.Payload,
        CreatedAt = job.CreatedAt,
        ParentId = job.ParentId,
        ContinuationCondition = condition,
        BatchId = batchId,
    };

    private static JobTransition Transition(JobState to, JobTransitionReason reason, AttemptDetachment? detachment) => new()
    {
        From = JobState.Enqueued,
        To = to,
        At = OverviewApp.Start,
        Node = "node-a",
        Reason = reason,
        Detachment = detachment,
    };

    private static JobLog LogWith(LogLevel level) => new()
    {
        Lines = [new JobLogLine { At = OverviewApp.Start, Level = level, Category = "Tests.Handler", Message = "m", Attempt = 1 }],
        Truncated = false,
        Size = 14,
    };

    private static JobInfo WithProgress(JobInfo job, double fraction) => new()
    {
        Id = job.Id,
        Name = job.Name,
        State = job.State,
        Queue = job.Queue,
        Payload = job.Payload,
        CreatedAt = job.CreatedAt,
        Progress = new JobProgress { Fraction = fraction, Attempt = 1, ReportedAt = OverviewApp.Start },
    };

    private static JobSummary WithProgress(JobSummary job, double fraction) => new()
    {
        Id = job.Id,
        Name = job.Name,
        State = job.State,
        Queue = job.Queue,
        Priority = job.Priority,
        CreatedAt = job.CreatedAt,
        ScheduledAt = job.ScheduledAt,
        RetryAt = job.RetryAt,
        Attempt = job.Attempt,
        MaxAttempts = job.MaxAttempts,
        ParentId = job.ParentId,
        Progress = new JobProgress { Fraction = fraction, Attempt = 1, ReportedAt = OverviewApp.Start },
    };

    private static async Task<Answer> AnswerAsync(OverviewApp app, string relative)
    {
        using var response = await app.App.GetAsync(TestApp.Path + "/api/" + relative);
        return new Answer(response.StatusCode, response.Content.Headers.ContentType?.MediaType, await response.Content.ReadAsStringAsync(Ct));
    }

    private static string Detail(string problem)
    {
        using var document = JsonDocument.Parse(problem);
        return document.RootElement.GetProperty("detail").GetString()!;
    }

    private static async Task<string> ProblemAsync(OverviewApp app, string relative, HttpStatusCode status)
    {
        using var response = await app.App.GetAsync(TestApp.Path + "/api/" + relative);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(status, body);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("detail").GetString()!;
    }

    private sealed record Answer(HttpStatusCode Status, string? MediaType, string Body);
}

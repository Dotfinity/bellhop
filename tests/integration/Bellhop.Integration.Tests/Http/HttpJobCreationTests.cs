using System.Net;
using System.Text.Json;
using Bellhop.Hosting;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Http;

/// <summary>
/// An HTTP job that sets an Authorization, Proxy-Authorization or Cookie header in any letter case, or whose URL carries
/// user information, is rejected on every path that creates one, from code and from configuration, with an error that
/// points to named HttpClient registrations, and nothing is stored; any other header is accepted, and the payload's JSON
/// names are the same whatever the serializer's naming policy.
/// </summary>
public sealed class HttpJobCreationTests
{
    private const string _secret = "sekret-9a41";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly HttpRequestJob _good = new() { Url = new Uri("https://api.example.com/ok"), Headers = new Dictionary<string, string> { ["X-Api-Key"] = "k" } };

    public static IEnumerable<string> Credentials => ["Authorization", "authorization", "PROXY-AUTHORIZATION", "Proxy-Authorization", "Cookie", "cOOKIE", "user information"];

    public static IEnumerable<string> Paths =>
    [
        "enqueue", "schedule at", "schedule after", "enqueue many", "continue with", "chain",
        "recurring add", "recurring add or update", "recurring trigger with a payload",
    ];

    public static TheoryData<string, string> EveryPathAndCredential()
    {
        var data = new TheoryData<string, string>();
        foreach (var path in Paths)
        {
            foreach (var credential in Credentials)
            {
                data.Add(path, credential);
            }
        }

        return data;
    }

    private static HttpRequestJob WithCredential(string credential) => credential == "user information"
        ? new HttpRequestJob { Url = new Uri($"https://ops:{_secret}@api.example.com/x") }
        : new HttpRequestJob { Url = new Uri("https://api.example.com/x"), Headers = new Dictionary<string, string> { ["X-Other"] = "1", [credential] = _secret } };

    [Theory]
    [Trait("Req", "INV-408")]
    [Trait("Req", "INV-404")]
    [MemberData(nameof(EveryPathAndCredential))]
    public async Task AJobWithACredential_IsRejectedOnEveryCreationPathFromCode_PointingToNamedRegistrations_AndNothingIsStored(string path, string credential)
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], worker: false);
        var manager = node.Node.Host.Services.GetRequiredService<IRecurringJobManager>();
        var parent = (await node.Client.EnqueueAsync(new PlainJob("parent", 1), ct: Ct)).JobId;
        await manager.AddAsync("existing", "0 * * * *", _good, ct: Ct);
        var jobsBefore = await KeyHolders.AllJobsAsync(node.Store);
        var recurringBefore = await node.Store.GetRecurringJobsAsync(Ct);
        var bad = WithCredential(credential);

        Func<Task> create = path switch
        {
            "enqueue" => () => node.Client.EnqueueAsync(bad, ct: Ct),
            "schedule at" => () => node.Client.ScheduleAsync(bad, JobNode.Start.AddHours(1), ct: Ct),
            "schedule after" => () => node.Client.ScheduleAsync(bad, TimeSpan.FromHours(1), ct: Ct),
            "enqueue many" => () => node.Client.EnqueueManyAsync([_good, bad, _good], ct: Ct),
            "continue with" => () => node.Client.ContinueWithAsync(parent, bad, ContinuationCondition.OnCompletion, ct: Ct),
            "chain" => () => node.Client.ChainAsync([new ChainStep(_good), new ChainStep(bad)], Ct),
            "recurring add" => () => manager.AddAsync("new-one", "0 * * * *", bad, ct: Ct),
            "recurring add or update" => () => manager.AddOrUpdateAsync("existing", "0 * * * *", bad, ct: Ct),
            _ => () => manager.TriggerAsync("existing", bad, Ct),
        };

        var failure = (await FluentActions.Awaiting(create).Should().ThrowAsync<ArgumentException>(path)).Which;

        failure.Message.Should().Contain("named HttpClient registration").And.Contain("UseForBellhopHttpJobs()").And.NotContain(_secret);
        (await KeyHolders.AllJobsAsync(node.Store)).Should().BeEquivalentTo(jobsBefore, $"{path} stored no job");
        (await node.Store.GetRecurringJobsAsync(Ct)).Should().BeEquivalentTo(recurringBefore, $"{path} stored no definition");
        node.Transport.Count.Should().Be(0);
    }

    public static TheoryData<string, HttpRequestJob> RequestsThatAreNotWhatTheySay => new()
    {
        { "a Host header", new HttpRequestJob { Url = new Uri("https://api.example.com/"), Headers = new Dictionary<string, string> { ["host"] = "internal.example.com" } } },
        { "CONNECT", new HttpRequestJob { Url = new Uri("https://api.example.com/"), Method = "CONNECT" } },
        { "TRACE", new HttpRequestJob { Url = new Uri("https://api.example.com/"), Method = "TRACE" } },
        { "a line break in a value", new HttpRequestJob { Url = new Uri("https://api.example.com/"), Headers = new Dictionary<string, string> { ["X-Note"] = "a\r\nHost: internal" } } },
        { "file:", new HttpRequestJob { Url = new Uri("file:///etc/passwd") } },
        { "ftp:", new HttpRequestJob { Url = new Uri("ftp://api.example.com/") } },
        { "gopher:", new HttpRequestJob { Url = new Uri("gopher://127.0.0.1:6379/_x") } },
        { "a relative URL", new HttpRequestJob { Url = new Uri("/orders", UriKind.Relative) } },
    };

    [Theory]
    [Trait("Req", "INV-408")]
    [MemberData(nameof(RequestsThatAreNotWhatTheySay))]
    public async Task AJobThatWouldChangeWhatItsRequestIs_IsRejectedWhenItIsCreated_AndNothingIsStored(string what, HttpRequestJob job)
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], worker: false);

        var failure = await FluentActions.Awaiting(() => node.EnqueueAsync(job)).Should().ThrowAsync<ArgumentException>(what);

        failure.Which.Message.Should().StartWith("The HTTP job is not valid, so nothing was stored.", what);
        (await KeyHolders.AllJobsAsync(node.Store)).Should().BeEmpty(what);
    }

    [Theory]
    [Trait("Req", "INV-408")]
    [InlineData("X-Api-Key")]
    [InlineData("X-Authorization")]
    [InlineData("Authorization-Token")]
    [InlineData("Cookies")]
    [InlineData("Set-Cookie")]
    [InlineData("Proxy-Authenticate")]
    public async Task AJobWithOtherHeadersOnly_IsAcceptedOnEveryPath(string header)
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], worker: false);
        var manager = node.Node.Host.Services.GetRequiredService<IRecurringJobManager>();
        var job = new HttpRequestJob { Url = new Uri("https://api.example.com/x"), Headers = new Dictionary<string, string> { [header] = "value" } };

        var enqueued = await node.Client.EnqueueAsync(job, ct: Ct);
        await node.Client.ScheduleAsync(job, TimeSpan.FromHours(1), ct: Ct);
        await node.Client.EnqueueManyAsync([job, job], ct: Ct);
        await node.Client.ContinueWithAsync(enqueued.JobId, job, ContinuationCondition.OnSuccess, ct: Ct);
        await node.Client.ChainAsync([new ChainStep(job), new ChainStep(job)], Ct);
        await manager.AddAsync("accepted", "0 * * * *", job, ct: Ct);

        (await KeyHolders.AllJobsAsync(node.Store)).Should().HaveCount(7);
        (await node.Store.GetRecurringJobsAsync(Ct)).Should().ContainSingle(r => r.Name == "accepted");
    }

    [Theory]
    [Trait("Req", "INV-408")]
    [Trait("Req", "INV-404")]
    [InlineData("Authorization")]
    [InlineData("cookie")]
    [InlineData("user information")]
    public async Task ARecurringJobDeclaredInCodeWithACredential_FailsTheStart_AndStoresNothing(string credential)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store, worker: true, claims: false, configure: b => b.AddHttpJobs().AddRecurring("ping", "*/5 * * * *", WithCredential(credential)));

        var failure = await StartFailsAsync(node);

        failure.ToString().Should().Contain("named HttpClient registration").And.NotContain(_secret);
        node.Host.Node().State.Should().Be(NodeState.StartupFailed);
        (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Should().BeEmpty();
    }

    public static TheoryData<string> CredentialPayloads => new(
        """{"url": "https://api.example.com/", "headers": {"Authorization": "Bearer SECRET"}}""",
        """{"url": "https://api.example.com/", "headers": {"proxy-authorization": "Basic SECRET"}}""",
        """{"url": "https://api.example.com/", "headers": {"X-Ok": "1", "COOKIE": "s=SECRET"}}""",
        """{"url": "https://ops:SECRET@api.example.com/"}""");

    [Theory]
    [Trait("Req", "INV-408")]
    [Trait("Req", "INV-404")]
    [MemberData(nameof(CredentialPayloads))]
    public async Task ARecurringJobInConfigurationWithACredential_IsRejectedWhenItIsLoaded_FailingTheStart_AndNothingIsStored(string payload)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(store, worker: true, claims: false, configure: b => b.AddHttpJobs(), configuration: HttpEntry("ping", payload));

        var failure = await StartFailsAsync(node);

        failure.Message.Should().StartWith("Bellhop's recurring jobs are not declared correctly: ")
            .And.Contain("\"ping\"").And.Contain("named HttpClient registration").And.NotContain(_secret);
        (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "INV-408")]
    [Trait("Req", "INV-404")]
    [MemberData(nameof(CredentialPayloads))]
    public async Task AReloadThatGivesAConfiguredRecurringJobACredential_IsRefused_AndTheStoredDefinitionStays(string payload)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var configuration = new ReloadableConfiguration(HttpEntry("ping", """{"url": "https://api.example.com/"}"""));
        await using var node = await RecurringConfiguration.StartAsync(store, configuration, b => b.AddHttpJobs());
        var before = await store.RecurringAsync("ping");
        before.Should().NotBeNull();

        configuration.Reload(HttpEntry("ping", payload.Replace("SECRET", _secret, StringComparison.Ordinal)));
        await node.RunHeartbeatsAsync();
        await node.RunHeartbeatsAsync();

        (await store.RecurringAsync("ping")).Should().BeEquivalentTo(before, "the reload is refused");
        var refused = node.Logged("RecurringConfigurationRefused").Should().ContainSingle().Subject;
        (refused.EventId.Id, refused.Level).Should().Be((2173, LogLevel.Warning));
        refused.Message.Should().Contain("\"ping\"").And.Contain("named HttpClient registration").And.NotContain(_secret);
        node.Logs.Entries.Should().NotContain(e => e.Message.Contains(_secret, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "INV-404")]
    [Trait("Req", "INV-408")]
    public async Task AConfiguredPayloadThatNamesItsHeadersInAnotherCase_IsStoredWithoutTheCredential_OrNotAtAll()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var payload = $$$"""{"url": "https://api.example.com/", "Headers": {"Authorization": "Bearer {{{_secret}}}"}, "HEADERS": {"Cookie": "{{{_secret}}}"}}""";
        await using var node = JobNode.Create(store, worker: true, claims: false, configure: b => b.AddHttpJobs(), configuration: HttpEntry("ping", payload));

        try
        {
            await node.Host.StartAsync(Ct);
        }
        catch (InvalidOperationException)
        {
            (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Should().BeEmpty();
            return;
        }

        (await store.RecurringAsync("ping"))!.Payload.Should().NotContain(_secret, "a property the serializer does not read is not stored");
    }

    [Fact]
    [Trait("Req", "INV-408")]
    [Trait("Req", "INV-404")]
    public async Task OverRandomPayloads_AJobOrDefinitionIsStored_ExactlyWhenItCarriesNoCredentialHeaderAndNoUserInformation()
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], worker: false);
        var manager = node.Node.Host.Services.GetRequiredService<IRecurringJobManager>();
        string[] names = ["Authorization", "Proxy-Authorization", "Cookie", "X-Api-Key", "Accept", "X-Cookie", "Authorization-Id"];
        var stored = 0;
        var rejected = 0;
        await RandomCases.ForAllAsync(200, async random =>
        {
            var headers = names.Where(_ => random.Next(5) == 0)
                .ToDictionary(n => string.Concat(n.Select(c => random.Chance() ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c))), _ => _secret);
            var userInfo = random.Next(6) switch
            {
                0 => "ops:pw@",
                1 => "ops@",
                2 => ":pw@",
                _ => "",
            };
            var job = new HttpRequestJob { Url = new Uri($"https://{userInfo}api.example.com/{random.Next()}"), Headers = headers };
            var credential = userInfo.Length > 0 || headers.Keys.Any(k => k.ToUpperInvariant() is "AUTHORIZATION" or "PROXY-AUTHORIZATION" or "COOKIE");
            var jobsBefore = (await KeyHolders.AllJobsAsync(node.Store)).Count;
            var definitionsBefore = (await node.Store.GetRecurringJobsAsync(Ct)).Count;
            var asDefinition = random.Chance();

            Func<Task> create = asDefinition
                ? () => manager.AddAsync($"r-{jobsBefore}-{definitionsBefore}", "0 * * * *", job, ct: Ct)
                : () => node.Client.EnqueueAsync(job, ct: Ct);
            if (credential)
            {
                await FluentActions.Awaiting(create).Should().ThrowAsync<ArgumentException>();
                rejected++;
            }
            else
            {
                await create();
                stored++;
            }

            (await KeyHolders.AllJobsAsync(node.Store)).Count.Should().Be(jobsBefore + (!credential && !asDefinition ? 1 : 0));
            (await node.Store.GetRecurringJobsAsync(Ct)).Count.Should().Be(definitionsBefore + (!credential && asDefinition ? 1 : 0));
        });

        (stored, rejected).Should().Match<(int Stored, int Rejected)>(c => c.Stored > 30 && c.Rejected > 30, "both outcomes are tried");
    }

    [Theory]
    [Trait("Req", "TECH-114")]
    [Trait("Req", "REQ-421")]
    [InlineData("code")]
    [InlineData("configuration")]
    public async Task TheSamePayload_PredicateIncluded_IsAcceptedFromCodeAndFromConfiguration_AndRuns(string from)
    {
        const string payload = """{"url": "https://status.example.com/ping", "successPredicate": {"path": "$.status", "equals": "ok"}}""";
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await HttpJobNode.StartAsync(
            ["status.example.com"],
            store: store,
            configuration: from == "configuration" ? HttpEntry("status-ping", payload) : null);
        node.Transport.Respond = (_, _) => RecordingHttpHandler.Answer(HttpStatusCode.OK, """{"status": "ok"}""");

        JobId id;
        if (from == "code")
        {
            id = await node.EnqueueAsync(JsonSerializer.Deserialize<HttpRequestJob>(payload)!);
        }
        else
        {
            var stored = (await store.RecurringAsync("status-ping"))!;
            JsonSerializer.Deserialize<HttpRequestJob>(stored.Payload!)!.SuccessPredicate!.EqualTo.Should().Be("ok");
            id = (await node.Node.Host.Services.GetRequiredService<IRecurringJobManager>().TriggerAsync("status-ping", ct: Ct)).JobId!;
        }

        await node.RunUntilAsync(id, JobState.Succeeded);
        node.Transport.Requests.Single().Url.Should().Be(new Uri("https://status.example.com/ping"));
    }

    [Fact]
    [Trait("Req", "TECH-114")]
    public async Task AConfiguredPayloadWithAnInvalidPredicate_FailsTheStart()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = JobNode.Create(
            store, worker: true, claims: false, configure: b => b.AddHttpJobs(),
            configuration: HttpEntry("status-ping", """{"url": "https://status.example.com/", "successPredicate": {"path": "$..status", "equals": "ok"}}"""));

        (await StartFailsAsync(node)).Message.Should().Contain("\"status-ping\"").And.Contain("success predicate's path is not valid");
    }

    [Fact]
    [Trait("Req", "TECH-114")]
    public async Task ThePayloadsJsonNames_AreCamelCase_WhateverTheSerializersNamingPolicy()
    {
        var serializer = new SystemTextJsonJobSerializer(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper });
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], worker: false, configure: b => b.Services.AddSingleton<IJobSerializer>(serializer));
        var job = new HttpRequestJob
        {
            Url = new Uri("https://api.example.com/"),
            Method = "POST",
            Body = "{}",
            ContentType = "application/json",
            SuccessPredicate = new HttpSuccessPredicate { Path = "$.ok", Exists = true },
        };

        var id = await node.EnqueueAsync(job);

        using var payload = JsonDocument.Parse(node.Job(id).Payload);
        payload.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            "method", "url", "headers", "sensitiveHeaders", "body", "contentType", "clientName", "timeout", "acceptedStatusCodes", "successPredicate", "responseCaptureLimit");
        payload.RootElement.GetProperty("successPredicate").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("path", "equals", "exists");
    }

    [Fact]
    [Trait("Req", "INV-408")]
    public async Task ANodeWithoutHttpJobs_NeitherCreatesNorRunsThem()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new ManualClock(JobNode.Start)));

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(_good, ct: Ct)).Should().ThrowAsync<InvalidOperationException>();
    }

    private static Dictionary<string, string?> HttpEntry(string name, string payload) =>
        RecurringConfiguration.Entry(name, ("Job", HttpRequestJob.JobName), ("Schedule", "*/5 * * * *"), ("Payload", payload.Replace("SECRET", _secret, StringComparison.Ordinal)));

    private static async Task<Exception> StartFailsAsync(JobNode node)
    {
        try
        {
            await node.Host.StartAsync(Ct);
        }
        catch (Exception exception)
        {
            SecretScan.Scan(exception);
            return exception;
        }

        throw new InvalidOperationException("The host's start was expected to fail, but it succeeded.");
    }
}

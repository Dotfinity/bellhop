using System.Text.Json;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Http;

/// <summary>
/// A destination the outbound rules refuse dead-letters the job on the attempt that found it, with attempts left,
/// without sending anything and with a reason that names the rule; so does a stored payload that carries credentials.
/// The dead letter is an ordinary one, so its OnFailure and OnCompletion continuations are enqueued.
/// </summary>
public sealed class OutboundRefusalTests
{
    private const string _secret = "sekret-c0ffee";

    private static readonly EnqueueOptions _fiveAttempts = new() { MaxAttempts = 5, RetryDelays = [TimeSpan.FromSeconds(1)] };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestJob To(string url) => new() { Url = new Uri(url) };

    [Fact]
    [Trait("Req", "INV-401")]
    [Trait("Req", "REQ-434")]
    [Trait("Req", "SCN-401")]
    public async Task NoAllowlistConfigured_EveryHttpJob_IsDeadLetteredOnItsFirstAttempt_WithoutARequest()
    {
        await using var node = await HttpJobNode.StartAsync();
        string[] urls = ["https://api.example.com/", "http://localhost:8080/", "http://127.0.0.1/", "http://[::1]/", "http://169.254.169.254/latest"];

        var ids = new List<JobId>();
        foreach (var url in urls)
        {
            ids.Add(await node.EnqueueAsync(To(url), _fiveAttempts));
        }

        await node.RunUntilAsync(ids, () => ids.All(id => node.Job(id).State == JobState.DeadLettered), "every job is dead-lettered");
        foreach (var id in ids)
        {
            AssertRefused(node, id, OutboundRule.DestinationAllowlist, "not on the destination allowlist");
        }

        node.Transport.Count.Should().Be(0);
        node.Node.Logged("OutboundRequestRefused").Select(e => e.Value("JobId")).Should().BeEquivalentTo(ids.Cast<object>());
    }

    [Fact]
    [Trait("Req", "REQ-434")]
    [Trait("Req", "INV-401")]
    public async Task AHostOffTheAllowlist_OnItsFirstAttemptWithAttemptsLeft_IsDeadLetteredOnThatAttempt_NamingTheAllowlistRule()
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"]);

        var id = await node.RunAsync(To("https://other.example.com/orders"), JobState.DeadLettered, _fiveAttempts);

        AssertRefused(node, id, OutboundRule.DestinationAllowlist, "The destination host other.example.com is not on the destination allowlist");
        node.Transport.Count.Should().Be(0);
        var warning = node.Node.Logged("OutboundRequestRefused").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level, warning.Value("Rule"), warning.Value("Host"))
            .Should().Be((2240, LogLevel.Warning, (object?)OutboundRule.DestinationAllowlist, (object?)"other.example.com"));
    }

    [Theory]
    [Trait("Req", "REQ-434")]
    [Trait("Req", "INV-402")]
    [InlineData("10.0.0.5")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task AWildcardCoveredHost_ResolvingPrivate_IsDeadLetteredAtOnce_NamingThePrivateAddressRule(string address)
    {
        await using var node = await HttpJobNode.StartAsync(["*.example.com"]);
        node.Resolver.Answer("api.example.com", address);

        var id = await node.RunAsync(To("https://api.example.com/"), JobState.DeadLettered, _fiveAttempts);

        AssertRefused(node, id, OutboundRule.PrivateAddress, "private-address rule");
        node.Transport.Count.Should().Be(0);
    }

    [Theory]
    [Trait("Req", "REQ-434")]
    [Trait("Req", "REQ-420")]
    [Trait("Req", "INV-402")]
    [InlineData("api.example.com", "93.184.216.34")]
    [InlineData("api.example.com", "10.0.0.5")]
    [InlineData("*.example.com", "93.184.216.34")]
    public async Task AHostThatIsAnEntry_OrCoveredAndPublic_IsNotRefused_AndItsRequestIsSent(string entry, string address)
    {
        await using var node = await HttpJobNode.StartAsync([entry]);
        node.Resolver.Answer("api.example.com", address);

        var id = await node.RunAsync(To("https://api.example.com/"), JobState.Succeeded, _fiveAttempts);

        node.Transport.Requests.Single().Url.Should().Be(new Uri("https://api.example.com/"));
        node.Job(id).Attempt.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-434")]
    [Trait("Req", "INV-401")]
    public async Task AHostRemovedFromTheAllowlistAfterTheJobWasEnqueued_IsRefusedWhenItRuns()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await HttpJobNode.StartAsync(["api.example.com"], store: store, worker: false);
        var id = await client.EnqueueAsync(To("https://api.example.com/"), _fiveAttempts);

        await using var worker = await HttpJobNode.StartAsync(["other.example.com"], store: store);
        await worker.RunUntilAsync(id, JobState.DeadLettered);

        AssertRefused(worker, id, OutboundRule.DestinationAllowlist, "api.example.com");
        (client.Transport.Count, worker.Transport.Count).Should().Be((0, 0));
    }

    [Fact]
    [Trait("Req", "REQ-434")]
    [Trait("Req", "INV-401")]
    public async Task TheAllowlistOfTheNodeThatRunsTheJob_Decides_NotThatOfTheNodeThatEnqueuedIt()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await HttpJobNode.StartAsync(store: store, worker: false);
        var id = await client.EnqueueAsync(To("https://api.example.com/"), _fiveAttempts);

        await using var worker = await HttpJobNode.StartAsync(["api.example.com"], store: store);
        await worker.RunUntilAsync(id, JobState.Succeeded);

        worker.Transport.Count.Should().Be(1);
    }

    [Theory]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-434")]
    [InlineData(ContinuationCondition.OnFailure, true)]
    [InlineData(ContinuationCondition.OnCompletion, true)]
    [InlineData(ContinuationCondition.OnSuccess, false)]
    public async Task AJobDeadLetteredByARefusal_EnqueuesItsOnFailureAndOnCompletionContinuations_AndNotOnSuccess(
        ContinuationCondition condition, bool enqueued)
    {
        // Both are stored before a worker exists, so the continuation awaits its parent when the parent is refused.
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var client = await HttpJobNode.StartAsync(["api.example.com"], store: store, worker: false);
        var parent = await client.EnqueueAsync(To("https://forbidden.example.com/"), _fiveAttempts);
        var child = (await client.Client.ContinueWithAsync(parent, new PlainJob("after", 1), condition, ct: Ct)).JobId;
        await using var node = await HttpJobNode.StartAsync(["api.example.com"], store: store);

        await node.RunUntilAsync(parent, JobState.DeadLettered);
        if (enqueued)
        {
            await node.Node.RunUntilAsync(() => node.Job(child).State is not JobState.Awaiting, "the continuation is released");
            var released = node.Store.History(child)[1];
            (released.From, released.To, released.Reason).Should().Be((JobState.Awaiting, JobState.Enqueued, JobTransitionReason.ParentDeadLettered));
        }
        else
        {
            await node.Node.RunPromotionAsync();
            node.Job(child).State.Should().Be(JobState.Awaiting, "an OnSuccess continuation never runs after a dead letter");
        }

        AssertRefused(node, parent, OutboundRule.DestinationAllowlist, "forbidden.example.com");
    }

    [Theory]
    [Trait("Req", "INV-404")]
    [Trait("Req", "REQ-434")]
    [InlineData("""{"url": "https://api.example.com/", "headers": {"Authorization": "Bearer SECRET"}}""")]
    [InlineData("""{"url": "https://api.example.com/", "headers": {"authorization": "Bearer SECRET", "X-Other": "1"}}""")]
    [InlineData("""{"url": "https://api.example.com/", "headers": {"PROXY-AUTHORIZATION": "Basic SECRET"}}""")]
    [InlineData("""{"url": "https://api.example.com/", "headers": {"cOOkie": "session=SECRET"}}""")]
    [InlineData("""{"url": "https://alice:SECRET@api.example.com/"}""")]
    [InlineData("""{"url": "https://SECRET@api.example.com/", "sensitiveHeaders": ["X-Api-Key"]}""")]
    public async Task AStoredPayloadThatCarriesCredentials_IsNeverSent_ButDeadLetteredByTheCredentialRule(string payload)
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"]);
        var id = await CreateDirectlyAsync(node, payload.Replace("SECRET", _secret, StringComparison.Ordinal));

        await node.RunUntilAsync(id, JobState.DeadLettered);

        AssertRefused(node, id, OutboundRule.PayloadCredentials, "Credentials are never taken from a job's payload");
        node.Transport.Count.Should().Be(0);
        node.Store.History(id)[^1].Failure!.Message.Should().NotContain(_secret);
        node.Node.Logs.Entries.Should().NotContain(e => e.Message.Contains(_secret, StringComparison.Ordinal)
            || (e.Exception != null && e.Exception.ToString().Contains(_secret, StringComparison.Ordinal)));
        node.Node.Logged("OutboundRequestRefused").Should().ContainSingle().Which.Value("Rule").Should().Be(OutboundRule.PayloadCredentials);
    }

    [Theory]
    [Trait("Req", "INV-408")]
    [Trait("Req", "REQ-434")]
    [InlineData("""{"url": "https://api.example.com/", "headers": {"Host": "internal.example.com"}}""")]
    [InlineData("""{"url": "file:///etc/passwd"}""")]
    [InlineData("""{"url": "gopher://api.example.com/_x"}""")]
    [InlineData("""{"url": "https://api.example.com/", "method": "CONNECT"}""")]
    [InlineData("""{"url": "https://api.example.com/", "headers": {"X-Note": "a\r\nX-Injected: 1"}}""")]
    [InlineData("""{"method": "GET"}""")]
    [InlineData("""{"url": "https://api.example.com/", "headers": null}""")]
    [InlineData("""{"url": "https://api.example.com/", "responseCaptureLimit": 2000000}""")]
    public async Task AStoredPayloadThatIsNotValid_IsNeverSent_ButDeadLetteredAsAPermanentFailure(string payload)
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com", "internal.example.com"]);
        var id = await CreateDirectlyAsync(node, payload);

        await node.RunUntilAsync(id, JobState.DeadLettered);

        var last = node.LastTransition(id);
        (last.Reason, last.Failure!.ExceptionType).Should().Be((JobTransitionReason.PermanentFailure, typeof(PermanentJobFailureException).FullName!));
        last.Failure.Message.Should().StartWith("The stored HTTP job is not valid, so the request was not sent.");
        node.Job(id).Attempt.Should().Be(1);
        node.Transport.Count.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-404")]
    public async Task OverRandomStoredPayloads_NoRequestEverCarriesACredentialOrUserInformationFromThePayload()
    {
        await using var node = await HttpJobNode.StartAsync(["api.example.com"]);
        string[] names = ["Authorization", "Proxy-Authorization", "Cookie", "X-Api-Key", "Accept", "X-Authorization", "Cookies", "Set-Cookie"];
        var random = new Random(48);
        var jobs = new List<(JobId Id, bool Credential)>();
        for (var i = 0; i < 60; i++)
        {
            var headers = names.Where(_ => random.Next(4) == 0)
                .ToDictionary(n => string.Concat(n.Select(c => random.Chance() ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c))), n => $"{_secret}-{i}");
            var userInfo = random.Next(5) == 0;
            var url = userInfo ? $"https://u{i}:{_secret}@api.example.com/{i}" : $"https://api.example.com/{i}";
            var payload = JsonSerializer.Serialize(new { url, headers });
            var credential = userInfo || headers.Keys.Any(k => k.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || k.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) || k.Equals("Cookie", StringComparison.OrdinalIgnoreCase));
            jobs.Add((await CreateDirectlyAsync(node, payload), credential));
        }

        await node.RunUntilAsync([.. jobs.Select(j => j.Id)], () => jobs.All(j => node.Job(j.Id).State is JobState.DeadLettered or JobState.Succeeded), "every job finished");

        jobs.Should().Contain(j => j.Credential).And.Contain(j => !j.Credential);
        foreach (var (id, credential) in jobs)
        {
            node.Job(id).State.Should().Be(credential ? JobState.DeadLettered : JobState.Succeeded);
        }

        node.Transport.Requests.Should().HaveCount(jobs.Count(j => !j.Credential));
        foreach (var request in node.Transport.Requests)
        {
            request.Url.UserInfo.Should().BeEmpty();
            request.Headers.Keys.Should().NotContain(k => k.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || k.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) || k.Equals("Cookie", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Writes an HTTP job with the payload straight into the store, past the check made at creation.</summary>
    private static async Task<JobId> CreateDirectlyAsync(HttpJobNode node, string payload) =>
        (await node.Store.CreateJobAsync(new NewJob(HttpRequestJob.JobName, payload, "default", maxAttempts: 5), "writer", Ct)).JobId;

    private static void AssertRefused(HttpJobNode node, JobId id, OutboundRule rule, string says)
    {
        var job = node.Job(id);
        (job.State, job.Attempt, job.MaxAttempts, job.RetryAt).Should().Be((JobState.DeadLettered, 1, 5, (DateTimeOffset?)null), "dead-lettered on its first attempt, with attempts left");
        var last = node.LastTransition(id);
        last.Reason.Should().Be(JobTransitionReason.PermanentFailure);
        last.Failure!.ExceptionType.Should().Be(typeof(OutboundRequestRefusedException).FullName);
        last.Failure.Message.Should().Contain(says);
        node.Node.Logged("OutboundRequestRefused").Should().Contain(e => Equals(e.Value("JobId"), id) && Equals(e.Value("Rule"), rule));
    }
}

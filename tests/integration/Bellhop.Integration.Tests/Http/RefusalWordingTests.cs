using System.Net;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Http;

/// <summary>
/// A refusal says the refused request was refused before it was sent, not that nothing was sent: a redirect hop can be
/// refused after the requests before it were sent, and is logged and dead-lettered as any refusal.
/// </summary>
public sealed class RefusalWordingTests
{
    private static HttpRequestJob To(string url) => new() { Url = new Uri(url) };

    [Fact]
    [Trait("Req", "REQ-434")]
    public async Task TheWarning_SaysTheRequestWasRefusedBeforeItWasSent()
    {
        await using var harness = HttpJobHarness.Create(["api.example.com"]);
        var context = JobContext.CreateForTest(jobId: new JobId("job-7"), jobName: HttpRequestJob.JobName);

        await FluentActions.Awaiting(() => harness.RunAsync(To("https://other.example.com/x"), context)).Should().ThrowAsync<OutboundRequestRefusedException>();

        harness.Logs.Entries.Should().ContainSingle(e => e.EventId.Id == 2240).Which.Message.Should().Be(
            "Job job-7 (\"Bellhop.HttpRequest\") was refused its outbound request to host other.example.com by the DestinationAllowlist rule " +
            "before it was sent, and the job is dead-lettered without a retry.");
    }

    [Theory]
    [Trait("Req", "REQ-434")]
    [InlineData(OutboundRule.DestinationAllowlist, "so the request was refused before it was sent")]
    [InlineData(OutboundRule.PrivateAddress, "so the private-address rule refused the request before it was sent")]
    public async Task TheRefusal_SaysTheRequestWasRefusedBeforeItWasSent_NotThatNothingWas(OutboundRule rule, string says)
    {
        await using var harness = HttpJobHarness.Create(["*.example.com"]);
        harness.Resolver.Answer("api.example.com", "10.0.0.5");
        var url = rule == OutboundRule.DestinationAllowlist ? "https://api.other.test/" : "https://api.example.com/";

        var refused = (await FluentActions.Awaiting(() => harness.RunAsync(To(url))).Should().ThrowAsync<OutboundRequestRefusedException>()).Which;

        refused.Rule.Should().Be(rule);
        refused.Message.Should().Contain(says).And.NotContain("was not sent").And.NotContain("nothing was sent");
    }

    [Fact]
    [Trait("Req", "REQ-434")]
    [Trait("Req", "INV-402")]
    public async Task ARedirectHopRefusedByThePrivateAddressRule_AfterTheFirstHopWasSent_IsLoggedAndDeadLetteredAtOnce()
    {
        await using var node = await HttpJobNode.StartAsync(["*.example.com"], maxRedirects: 2);
        node.Resolver.AnswerInTurn("api.example.com", ["93.184.216.34"], ["10.0.0.5"]);
        node.Transport.Respond = (_, n) => n == 0 ? RecordingHttpHandler.Redirect(HttpStatusCode.Found, "/next") : RecordingHttpHandler.Answer(HttpStatusCode.OK);

        var id = await node.RunAsync(To("https://api.example.com/start"), JobState.DeadLettered, new EnqueueOptions { MaxAttempts = 5 });

        var last = node.LastTransition(id);
        (node.Job(id).Attempt, last.Reason, last.Failure!.ExceptionType)
            .Should().Be((1, JobTransitionReason.PermanentFailure, typeof(OutboundRequestRefusedException).FullName!));
        last.Failure.Message.Should().Contain("before it was sent");
        node.Node.Logged("OutboundRequestRefused").Should().ContainSingle().Which.Message.Should().Contain("by the PrivateAddress rule before it was sent");
        node.Transport.Requests.Select(r => r.Url.AbsolutePath).Should().Equal(["/start"], "the first hop was sent; the refused one was not");
    }
}

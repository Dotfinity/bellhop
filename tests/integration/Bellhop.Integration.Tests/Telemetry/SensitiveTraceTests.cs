using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Telemetry;

/// <summary>
/// No span of the "Bellhop" activity source holds a payload's [Sensitive] value: not its name, a tag, an event, a link
/// or its status, at enqueue or at an execution that succeeds or fails with an exception quoting the value. Read with a
/// hand-written ActivityListener, on a worker host over the in-memory store with fake clocks.
/// </summary>
[Collection(typeof(TelemetryListeners))]
public sealed class SensitiveTraceTests
{
    private const string _key = "trace-key-3b9d\"<x>";
    private const string _password = "trace-pw-77c1";
    private const long _account = 70615243312;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] Secrets => [_key, _password, _account.ToString(CultureInfo.InvariantCulture), JsonEncodedText.Encode(_key).ToString()];

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "TECH-97")]
    [Trait("Req", "NFR-41")]
    public async Task TheSpansOfAJobWithSensitiveMembers_EnqueuedRunFailedAndRetried_HoldNoneOfItsValues()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var script = new SensitiveScript
        {
            Default = (received, ctx, _, _) =>
            {
                var job = (SensitiveJob)received;
                return ctx.Attempt == 1
                    ? Task.FromException(new InvalidOperationException($"the key {job.ApiKey} and the password {job.Login.Password} were refused"))
                    : Task.CompletedTask;
            },
        };
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddSensitiveJobs(script));
        var options = new EnqueueOptions { MaxAttempts = 2, RetryDelays = [TimeSpan.Zero], Timeout = TimeSpan.FromDays(30) };

        var retried = (await node.Client.EnqueueAsync(new SensitiveJob("retried", "visible-name", _key, _account, new SensitiveLogin("visible-user", _password)), options, Ct)).JobId;
        var deadLettered = (await node.Client.EnqueueAsync(new SensitiveJob("dead", "visible-name", _key, _account, new SensitiveLogin("visible-user", _password)), new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;
        await node.RunUntilAsync(
            () => spans.ExecutionsOf(retried).Count == 2 && spans.ExecutionsOf(deadLettered).Count == 1,
            "both executions of the retried job and the one of the dead-lettered job ended");

        spans.ExecutionsOf(retried).Select(s => s.Status).Should().Equal([ActivityStatusCode.Error, ActivityStatusCode.Unset], "the first attempt failed");
        spans.ExecutionsOf(deadLettered).Single().GetTagItem("error.type").Should().Be(typeof(InvalidOperationException).FullName);
        var bellhop = spans.Stopped.Where(s => s.Source.Name == "Bellhop").ToList();
        bellhop.Should().Contain(spans.Of(retried)).And.Contain(spans.Of(deadLettered));
        foreach (var span in bellhop)
        {
            SecretScan.Find(RecordingActivityListener.TextOf(span), Secrets).Should().BeEmpty("span {0} of the Bellhop source holds no [Sensitive] value", span.DisplayName);
        }
    }
}

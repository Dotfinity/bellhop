using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Logging;

/// <summary>
/// A job's captured log never holds its payload's [Sensitive] values: not where the handler logs the payload object as a
/// structured property, the value as a plain argument, the payload as JSON, or an exception that quotes it; the other
/// values stay as written and the handler still receives the payload as enqueued. A payload type with nothing marked is
/// logged as written. In-memory store, fake clocks.
/// </summary>
public sealed class SensitiveCaptureTests
{
    private const string _key = "ak-7f3c9e\"<q>";
    private const string _password = "pw-51be20";
    private const long _account = 90817263545;

    private static readonly EnqueueOptions _twoAttempts = new() { MaxAttempts = 2, RetryDelays = [TimeSpan.Zero], Timeout = TimeSpan.FromDays(30) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The values, and the key as the stored JSON escapes it.</summary>
    private static string[] Secrets => [_key, _password, _account.ToString(System.Globalization.CultureInfo.InvariantCulture), JsonEncodedText.Encode(_key).ToString()];

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "NFR-41")]
    public async Task AHandlerLoggingThePayloadAndItsSecrets_AndFailingWithOne_LeavesNoSecretInAnyCapturedLine_ButKeepsTheOtherValues()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var script = new SensitiveScript().On("capture", (received, ctx, injected, _) =>
        {
            var job = (SensitiveJob)received;
            var json = JsonSerializer.Serialize(job);
            var refused = new InvalidOperationException($"the key {job.ApiKey} was refused for {job.Login.User}");
            SensitiveLines.Payload(ctx.Logger, job);
            SensitiveLines.Text(injected, job.ApiKey);
            SensitiveLines.Text(ctx.Logger, job.Login.Password);
            SensitiveLines.Number(ctx.Logger, job.AccountNumber);
            SensitiveLines.Text(ctx.Logger, json);
            SensitiveLines.Failed(ctx.Logger, refused, job.Name);
            return ctx.Attempt == 1 ? Task.FromException(refused) : Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddSensitiveJobs(script));
        var enqueued = new SensitiveJob("capture", "visible-name", _key, _account, new SensitiveLogin("visible-user", _password));

        var id = (await node.Client.EnqueueAsync(enqueued, _twoAttempts, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded on its second attempt");

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Select(l => l.Attempt).Distinct().Should().Equal([1, 2], "both attempts logged");
        SecretScan.Find(Text(log), Secrets).Should().BeEmpty("no message, property value or exception of a captured line holds a [Sensitive] value");
        const string shown = "SensitiveJob { Label = capture, Name = visible-name, ApiKey = ***, AccountNumber = ***, Login = SensitiveLogin { User = visible-user, Password = *** } }";
        foreach (var attempt in new[] { 1, 2 })
        {
            var lines = log.Lines.Where(l => l.Attempt == attempt).ToList();
            var payload = lines.Single(l => l.Message.StartsWith("running ", StringComparison.Ordinal));
            payload.Message.Should().Be("running " + shown, "the payload object keeps its other members' values");
            payload.Properties.Should().Equal([new KeyValuePair<string, string?>("Payload", shown)], "the structured property is masked as the message is");
            lines.Where(l => l.Message.StartsWith("value ", StringComparison.Ordinal) && !l.Message.StartsWith("value {", StringComparison.Ordinal))
                .Select(l => (l.Message, l.Properties.Single().Value)).Should().Equal([("value ***", "***"), ("value ***", "***")], "a value logged as a plain argument");
            lines.Single(l => l.Message.StartsWith("number ", StringComparison.Ordinal)).Message.Should().Be("number ***", "a number logged as itself");
            var json = lines.Single(l => l.Message.StartsWith("value {", StringComparison.Ordinal)).Message;
            using (var document = JsonDocument.Parse(json["value ".Length..].Replace("\"AccountNumber\":***", "\"AccountNumber\":\"***\"", StringComparison.Ordinal)))
            {
                var root = document.RootElement;
                (root.GetProperty("Name").GetString(), root.GetProperty("ApiKey").GetString(), root.GetProperty("Login").GetProperty("User").GetString(), root.GetProperty("Login").GetProperty("Password").GetString())
                    .Should().Be(("visible-name", "***", "visible-user", "***"), "the payload logged as JSON, with the key as the JSON escapes it");
            }

            lines.Single(l => l.Message == "visible-name failed").Exception.Should().StartWith(
                "System.InvalidOperationException: the key *** was refused for visible-user", "an exception quoting the value, logged with a line");
        }

        script.Received["capture"].Should().Equal([enqueued, enqueued], "each attempt's handler receives the payload as enqueued");
        node.Logs.Entries.Should().Contain(
            e => e.Message.Contains(_key, StringComparison.Ordinal), "the capture masks what it stores; the other logging providers receive the lines as written");
    }

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-165")]
    public async Task ALineThatFitsTheLimitOnlyOnceMasked_IsStored_AsItsSizeIsCountedAfterMasking()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var longKey = "lk-" + new string('k', 9000);
        var script = new SensitiveScript().On("long", (received, ctx, _, _) =>
        {
            SensitiveLines.Text(ctx.Logger, ((SensitiveJob)received).ApiKey);
            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b =>
            b.AddSensitiveJobs(script).Configure(o => o.CapturedLogLimit = 4096));

        var id = (await node.Client.EnqueueAsync(new SensitiveJob("long", "n", longKey, _account, new SensitiveLogin("u", _password)), _twoAttempts, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Should().ContainSingle(l => l.Message == "value ***", "the line is 9 KB as written, but only its masked text is stored");
        log.Truncated.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-165")]
    public async Task APayloadTypeWithNoSensitiveMember_IsLoggedAsWritten()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var script = new SensitiveScript().On("open", (received, ctx, _, _) =>
        {
            var job = (OpenJob)received;
            SensitiveLines.Payload(ctx.Logger, job);
            SensitiveLines.Text(ctx.Logger, job.ApiKey);
            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddSensitiveJobs(script));

        var id = (await node.Client.EnqueueAsync(new OpenJob("open", "visible-name", _key), _twoAttempts, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Select(l => l.Message).Should().Equal(
            [$"running OpenJob {{ Label = open, Name = visible-name, ApiKey = {_key} }}", $"value {_key}"], "nothing is marked, so nothing is masked");
    }

    private static string Text(JobLog log) =>
        string.Join('\n', log.Lines.SelectMany(l => new[] { l.Category, l.Message, l.Exception }.Concat(l.Properties.SelectMany(p => new[] { p.Key, p.Value }))));
}

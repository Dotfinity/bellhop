using System.Globalization;
using System.Text.Json;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Logging;

/// <summary>
/// An inline run, by Inline execution's creating call or by the test harness's drain, files only its handler's lines to
/// its job's log: run inside another job's handler, none of its claim and outcome lines, whose failure line quotes the
/// job's exception, reach the outer job's log. Every line of the run, its handler's and Bellhop's own, carries the job's
/// identity once. In-memory store, fake clocks; the drain is the harness's path, a claim then the runner's RunAsync.
/// </summary>
public sealed class InlineCaptureTests
{
    private const string _key = "ak-inline-5d1e";
    private const string _password = "pw-inline-77c0";
    private const long _account = 70315528461;
    private const string _inline = "run by the creating call";
    private const string _drained = "run by the harness's drain";

    private static readonly string[] _scopeKeys = ["JobId", "JobName", "Attempt", "Queue", "CorrelationId"];

    private static readonly string[] _secrets = [_key, _password, _account.ToString(CultureInfo.InvariantCulture)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Runs => new() { _inline, _drained };

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-165")]
    [MemberData(nameof(Runs))]
    public async Task AJobRunInlineInsideAnotherJobsHandler_FilesNoneOfItsClaimOrFailureLinesToTheOuterJobsLog_AndItsHandlersLinesToItsOwn(string how)
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        IJobClient? client = null;
        JobId? nested = null;
        var logScript = new LogScript().On("outer", async (ctx, injected, ct) =>
        {
            LogLines.Text(ctx.Logger, "outer before");
            try
            {
                await client!.EnqueueAsync(Nested(), ct: ct);
            }
            catch (InvalidOperationException thrown) when (thrown.Message.StartsWith("nested refused", StringComparison.Ordinal))
            {
                // Inline execution rethrows the nested job's failure to the creating call, after its outcome is written.
            }

            LogLines.Text(injected, "outer after");
        });
        var sensitiveScript = new SensitiveScript().On("nested", (received, ctx, injected, _) =>
        {
            var job = (SensitiveJob)received;
            nested = ctx.JobId;
            SensitiveLines.Text(injected, job.Name);
            return Task.FromException(new InvalidOperationException($"nested refused the key {job.ApiKey} of {job.Login.Password}, account {job.AccountNumber}"));
        });
        await using var node = await StartInlineAsync(store, b => b.AddLogJobs(logScript).AddSensitiveJobs(sensitiveScript));
        client = node.Client;

        await RunAsync(node, store, new LogJob("outer"), "LogJob", how);
        var outer = logScript.Contexts["outer"].JobId;

        store.Job(outer).State.Should().Be(JobState.Succeeded, "the outer handler caught the nested job's failure");
        nested.Should().NotBeNull("the nested job ran inside the outer job's handler");
        store.Job(nested!).State.Should().Be(JobState.DeadLettered, "Inline execution never retries");
        var outerLog = (await store.GetJobLogAsync(outer, Ct))!;
        outerLog.Lines.Select(l => (l.Category, l.Message)).Should().Equal(
            [(typeof(LogJobHandler).FullName!, "outer before"), (typeof(LogScript).FullName!, "outer after")],
            "the nested run's claim, failure and dead-letter lines are written in its own scope, which captures none of them");
        SecretScan.Find(Text(outerLog), _secrets).Should().BeEmpty("the nested job's failure line, which quotes its values, is not in the outer job's log");
        var nestedLog = (await store.GetJobLogAsync(nested!, Ct))!;
        nestedLog.Lines.Select(l => (l.Category, l.Message)).Should().Equal(
            [(typeof(SensitiveScript).FullName!, "value visible-name")], "the nested handler's line is its own job's, and Bellhop's own lines are no job's");
        SecretScan.Find(Text(nestedLog), _secrets).Should().BeEmpty();
        node.Logged("JobExecutionFailed").Should().ContainSingle("the nested failure still reaches the application's other providers")
            .Which.Value("JobId").Should().Be(nested);
    }

    [Theory]
    [Trait("Req", "NFR-56")]
    [Trait("Req", "REQ-165")]
    [MemberData(nameof(Runs))]
    public async Task EveryLineOfAnInlineRun_ItsHandlersAndItsClaimAndOutcomeLines_CarriesTheJobsIdentity_OnceEach(string how)
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        var scoped = new ScopeCapturingLoggerProvider();
        JobId? ran = null;
        var script = new SensitiveScript().On("scoped", async (received, ctx, injected, ct) =>
        {
            var job = (SensitiveJob)received;
            ran = ctx.JobId;
            SensitiveLines.Text(ctx.Logger, "via the context");
            SensitiveLines.Text(injected, "via the injected logger");
            await Task.Run(() => SensitiveLines.Text(injected, "via a task"), ct);
            Task flowless;
            using (ExecutionContext.SuppressFlow())
            {
                flowless = Task.Run(() => SensitiveLines.Text(ctx.Logger, "via a callback"), ct);
            }

            await flowless;
            throw new InvalidOperationException($"scoped refused the key {job.ApiKey}");
        });
        await using var node = await StartInlineAsync(store, b =>
        {
            b.Services.AddLogging(logging => logging.AddProvider(scoped).AddFilter<ScopeCapturingLoggerProvider>(null, LogLevel.Trace));
            b.AddSensitiveJobs(script);
        });

        await RunAsync(node, store, new SensitiveJob("scoped", "visible-name", _key, _account, new SensitiveLogin("u", _password)), SensitiveJob.StoredName, how);

        var id = ran!;
        var job = store.Job(id);
        job.State.Should().Be(JobState.DeadLettered);
        var expected = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["JobId"] = id.Value,
            ["JobName"] = SensitiveJob.StoredName,
            ["Attempt"] = 1,
            ["Queue"] = "default",
            ["CorrelationId"] = job.CorrelationId,
        };
        var handlerLines = scoped.Entries
            .Where(e => e.Category == typeof(SensitiveJobHandler).FullName || e.Category == typeof(SensitiveScript).FullName).ToList();
        handlerLines.Select(e => e.Message).Should().BeEquivalentTo(
            ["value via the context", "value via the injected logger", "value via a task", "value via a callback"], "every line the handler wrote was recorded");
        var runnerLines = scoped.Entries.Where(e => e.Category == typeof(InlineRunner).FullName).ToList();
        runnerLines.Should().HaveCount(3, "the run's claim, failure and dead-letter lines: {0}", string.Join(" | ", runnerLines.Select(e => e.Message)));
        handlerLines.Concat(runnerLines).Should().AllSatisfy(line =>
        {
            foreach (var key in _scopeKeys)
            {
                line.Scope.Where(p => p.Key == key).Select(p => p.Value)
                    .Should().ContainSingle("the line '{0}' carries {1} once", line.Message, key)
                    .Which.Should().Be(expected[key], "the line '{0}' carries its job's {1}", line.Message, key);
            }
        });
    }

    private static Task<JobNode> StartInlineAsync(InMemoryJobStore store, Action<BellhopBuilder> configure) =>
        JobNode.StartAsync(store, configure: b =>
        {
            b.EnableInlineExecution();
            configure(b);
        });

    private static SensitiveJob Nested() => new("nested", "visible-name", _key, _account, new SensitiveLogin("visible-user", _password));

    /// <summary>
    /// Runs the job as the creating call does, or stores it and runs it as the harness's drain does: a claim, then the
    /// runner's RunAsync without retries. A job that fails is not thrown.
    /// </summary>
    private static async Task RunAsync(JobNode node, InMemoryJobStore store, IJob job, string name, string how)
    {
        if (how == _inline)
        {
            try
            {
                await node.Client.EnqueueAsync(job, ct: Ct);
            }
            catch (InvalidOperationException thrown) when (thrown.Message.Contains("refused", StringComparison.Ordinal))
            {
                // Inline execution rethrows the job's failure to the creating call.
            }

            return;
        }

        var id = (await store.CreateJobAsync(
            new NewJob(name, JsonSerializer.Serialize<object>(job), "default", timeout: TimeSpan.FromDays(30), correlationId: "order-7"), "client", Ct)).JobId;
        var claimed = await node.Store.ClaimJobAsync(new JobClaim(node.Id, ["default"], [name], node.LeaseDuration), Ct);
        claimed!.Job.Id.Should().Be(id);
        await node.Host.Services.GetRequiredService<InlineRunner>().RunAsync(node.Store, claimed, retry: false, Ct);
    }

    private static string Text(JobLog log) =>
        string.Join('\n', log.Lines.SelectMany(l => new[] { l.Category, l.Message, l.Exception }.Concat(l.Properties.SelectMany(p => new[] { p.Key, p.Value }))));
}

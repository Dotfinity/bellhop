using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Testing.Tests.Inline;

/// <summary>
/// Starts a harness for the scripted, tenant and rated jobs, under Inline execution or in the normal mode, with the
/// test's log recorded.
/// </summary>
public static class InlineHarness
{
    public static readonly DateTimeOffset Start = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    /// <summary>How long a test that crosses threads waits for a step before it fails, so a deadlock fails instead of hanging.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    public static Task<BellhopTestHarness> StartAsync(
        Script script,
        RecordingLoggerFactory? log = null,
        Action<IServiceCollection>? services = null,
        bool inline = true) =>
        BellhopTestHarness.StartAsync(
            bellhop =>
            {
                if (inline)
                {
                    bellhop.UseInlineExecution();
                }

                bellhop.AddJob<ScriptedJob, ScriptedJobHandler>()
                    .AddJob<TenantJob, TenantJobHandler>()
                    .AddJob<RatedJob, RatedJobHandler>();
            },
            collection =>
            {
                collection.AddSingleton(script);
                if (log is not null)
                {
                    collection.AddSingleton<ILoggerFactory>(log);
                }

                services?.Invoke(collection);
            },
            new FakeTimeProvider(Start),
            TestContext.Current.CancellationToken);
}

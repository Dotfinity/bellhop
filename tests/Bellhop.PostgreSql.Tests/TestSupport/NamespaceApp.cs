using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// An application on a PostgreSQL database under a namespace, as Program.cs sets it up: <c>UsePostgres</c> with
/// <c>Bellhop:Namespace</c> in configuration, and a handler for <see cref="NamespacedJob"/>.
/// </summary>
internal static class NamespaceApp
{
    /// <summary>The PollInterval every application here runs with.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="ns">The namespace, or null to leave <c>Bellhop:Namespace</c> unset.</param>
    /// <param name="worker">A worker node when true, a client only when false.</param>
    /// <param name="settings">More configuration, under its full keys.</param>
    public static IHost Build(
        TestDatabase db,
        string? ns,
        TimeProvider clock,
        NamespaceRecorder recorder,
        bool worker = true,
        CapturingLoggerProvider? logs = null,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? settings = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Bellhop:PollInterval"] = Poll.ToString("c", CultureInfo.InvariantCulture),
        };
        if (ns is not null)
        {
            configuration["Bellhop:Namespace"] = ns;
        }

        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            configuration[key] = value;
        }

        var builder = HostingTesting.Builder(configuration);
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        builder.Services.AddSingleton(clock);
        builder.Services.AddSingleton(recorder);
        builder.Services.AddBellhop(bellhop =>
        {
            bellhop.UsePostgres(db.ConnectionString).AddJob<NamespacedJob, NamespacedJobHandler>();
            if (worker)
            {
                bellhop.AddWorker();
            }
            else
            {
                bellhop.AddClient();
            }

            configure?.Invoke(bellhop);
        });
        return builder.Build();
    }

    /// <summary>Starts the host and stops it again, as an application that ran once and went away.</summary>
    public static async Task RunAndStopAsync(IHost host)
    {
        using (host)
        {
            await host.StartAsync(Ct);
            await host.StopAsync(Ct);
        }
    }

    public static IJobClient Client(IHost host) => host.Services.GetRequiredService<IJobClient>();

    public static IRecurringJobManager Manager(IHost host) => host.Services.GetRequiredService<IRecurringJobManager>();

    /// <summary>Stops and disposes the host, also when the test has been cancelled.</summary>
    public static async Task StopAsync(IHost host)
    {
        try
        {
            await host.StopAsync(CancellationToken.None);
        }
        finally
        {
            host.Dispose();
        }
    }
}

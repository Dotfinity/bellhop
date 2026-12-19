using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Bellhop.Packaging.Tests.Dependencies;
using Bellhop.Packaging.Tests.TestSupport;

namespace Bellhop.Packaging.Tests.Packages;

/// <summary>
/// An application that installs the packed core package, and from Microsoft only the Generic Host, builds with the
/// package's analyzers and runs each part the core package carries against the in-memory store, with no other
/// first-party package.
/// </summary>
public sealed partial class CorePackageConsumerTests(PackedPackages packed) : IClassFixture<PackedPackages>
{
    // The application prints one line per part, in this order, and exits 0 only when every part passed.
    private static readonly string[] _parts =
    [
        "abstractions",
        "engine-and-hosting",
        "in-memory-store",
        "job-context-accessor",
        "health-check",
        "throttling",
        "http-jobs",
        "notifications",
        "tracing",
        "metrics",
    ];

    [Theory]
    [Trait("Req", "TECH-1")]
    [Trait("Req", "TECH-112")]
    [Trait("Req", "TECH-107")]
    [Trait("Req", "TECH-8")]
    [Trait("Req", "TECH-9")]
    [InlineData("net10.0")]
    [InlineData("net11.0")]
    public async Task ApplicationThatReferencesOnlyTheCorePackage_GetsItsAnalyzers_AndRunsEveryPartAgainstTheInMemoryStore(string framework)
    {
        var core = packed.Packages.Values.Should().ContainSingle(p => p.Id == "Bellhop").Subject;
        var root = Directory.CreateTempSubdirectory("bellhop-consumer-").FullName;
        try
        {
            // The Generic Host is the application's own choice: the core package needs only its abstractions.
            ConsumerApplication.Write(
                root,
                packed.Directory,
                [("Bellhop", core.Version), ("Microsoft.Extensions.Hosting", CentralVersion("Microsoft.Extensions.Hosting", framework))],
                new Dictionary<string, string> { ["Program.cs"] = _program, ["Unnamed.cs"] = _unnamed },
                executable: true,
                framework: framework);

            var (buildExitCode, buildOutput) = await ConsumerApplication.BuildAsync(root);

            buildExitCode.Should().Be(0, "the application builds; the output was:{0}{1}", Environment.NewLine, buildOutput);
            Reported(buildOutput).Should().Equal(
                [("Unnamed.cs", 1, "warning", "BELLHOP001")],
                "the package's analyzers report on the application, and its other code draws no diagnostic; the output was:{0}{1}",
                Environment.NewLine,
                buildOutput);

            var assets = File.ReadAllText(ConsumerApplication.AssetsFile(root));
            var graph = DependencyAudit.ReadRuntimeDependencies(assets, DependencyAudit.AuthorsFromPackageFolders(assets));
            graph.Packages.Select(p => p.Id).Where(id => id.StartsWith("Bellhop", StringComparison.OrdinalIgnoreCase)).Distinct()
                .Should().Equal(["Bellhop"], "every part is in the core package, so no other first-party package is restored");
            DependencyAudit.CoreViolations(graph with { Packages = [.. graph.Packages.Where(p => p.Id != "Bellhop")] })
                .Should().BeEmpty("the application gets only the BCL and Microsoft.Extensions.* with the core, neither ASP.NET Core nor EF Core");

            var (exitCode, output) = await ConsumerApplication.RunAsync(root, TimeSpan.FromMinutes(3), framework);

            ResultLines(output).Should().Equal(
                _parts.Select(p => "PASS " + p),
                "each part works from the core package alone; the output was:{0}{1}",
                Environment.NewLine,
                output);
            exitCode.Should().Be(0, "the application exits 0 only when every part passed; the output was:{0}{1}", Environment.NewLine, output);
        }
        finally
        {
            ConsumerApplication.Delete(root);
        }
    }

    // Registered and handled, so the missing [JobName] is the one thing the analyzers report on it.
    private const string _unnamed = """
        public sealed record Unnamed : Bellhop.Jobs.IJob;
        public sealed class UnnamedHandler : Bellhop.Jobs.IJobHandler<Unnamed>
        {
            public Task HandleAsync(Unnamed job, Bellhop.Jobs.JobContext ctx, CancellationToken ct) => Task.CompletedTask;
        }
        """;

    private const string _program = """
        using System.Collections.Concurrent;
        using System.Diagnostics;
        using System.Diagnostics.Metrics;
        using System.Net;
        using System.Net.Sockets;
        using System.Text;
        using Bellhop;
        using Bellhop.Attributes;
        using Bellhop.Execution;
        using Bellhop.Http;
        using Bellhop.Jobs;
        using Bellhop.Notifications;
        using Bellhop.Storage;
        using Bellhop.Throttling;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Diagnostics.HealthChecks;
        using Microsoft.Extensions.Hosting;
        using Microsoft.Extensions.Logging;

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        var failed = 0;
        void Check(string part, bool passed, string detail)
        {
            if (!passed)
            {
                failed++;
            }

            Console.WriteLine(passed ? $"PASS {part}" : $"FAIL {part}: {detail}");
        }

        var spans = new ConcurrentQueue<Activity>();
        using var activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Bellhop",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(activities);

        var succeededCount = 0L;
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Bellhop")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meters.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == "bellhop.jobs.succeeded")
            {
                Interlocked.Add(ref succeededCount, value);
            }
        });
        meters.Start();

        // The HTTP job's destination: a server on the loopback interface, so nothing leaves the machine.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var served = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var connection = await server.AcceptTcpClientAsync(ct);
                var stream = connection.GetStream();
                var received = new StringBuilder();
                var buffer = new byte[4096];
                while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer, ct);
                    if (read == 0)
                    {
                        break;
                    }

                    received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                Interlocked.Increment(ref served);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 4\r\nConnection: close\r\n\r\npong"), ct);
            }
        });

        var alertLog = new AlertCapture();
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddProvider(alertLog);
        builder.Services.AddSingleton<ThrottleProbe>();
        builder.Services.AddBellhop(bellhop => bellhop
            .Configure(options =>
            {
                options.DestinationAllowlist = ["127.0.0.1"];

                // The lease holder checks the notification rules every LeaseDuration / 3.
                options.LeaseDuration = TimeSpan.FromSeconds(3);
            })
            .UseInMemoryStore()
            .AddJob<Probe, ProbeHandler>()
            .AddJob<Serial, SerialHandler>()
            .AddJob<Limited, LimitedHandler>()
            .AddJob<Unnamed, UnnamedHandler>()
            .AddHttpJobs()
            .AddAlerts(alerts => alerts
                .AddRule(new NotificationRule { Name = "consumer-backlog", Trigger = NotificationTrigger.QueueDepth, Threshold = 0, Channel = "consumer-log" })
                .AddChannel(new NotificationChannel { Name = "consumer-log", Type = NotificationChannelType.Logger }))
            .AddWorker(worker =>
            {
                worker.Queues = ["default"];
                worker.Concurrency = 4;
            }));
        builder.Services.AddHealthChecks().AddBellhopHealthCheck();

        using var host = builder.Build();
        try
        {
            await host.StartAsync(ct);
            var jobs = host.Services.GetRequiredService<IJobClient>();
            var accessor = host.Services.GetRequiredService<IJobContextAccessor>();
            var wait = TimeSpan.FromSeconds(30);

            var probe = await jobs.EnqueueAsync(new Probe("hello"), ct: ct);
            var probed = await jobs.WaitForCompletionAsync(probe.JobId, wait, ct);
            var result = await jobs.GetResultAsync<ProbeResult>(probe.JobId, ct);
            Check("abstractions", result?.Echo == "hello", $"the result was {result}");
            Check("engine-and-hosting", probed is { State: JobState.Succeeded, Attempt: 1 }, $"the job was {probed?.State} at attempt {probed?.Attempt}");
            var store = host.Services.GetRequiredService<IJobStore>();
            Check("in-memory-store", store is InMemoryJobStore && (await jobs.GetAsync(probe.JobId, ct))?.Name == "consumer-probe", $"the store is {store.GetType()}");
            Check(
                "job-context-accessor",
                result?.ContextJobId == probe.JobId.Value && accessor.JobContext is null,
                $"inside the handler it gave {result?.ContextJobId} for {probe.JobId.Value}; outside, {accessor.JobContext?.JobId}");

            var health = host.Services.GetRequiredService<HealthCheckService>();
            var status = HealthStatus.Unhealthy;
            for (var run = 0; run < 20 && status != HealthStatus.Healthy; run++)
            {
                status = (await health.CheckHealthAsync(ct)).Entries["bellhop"].Status;
                await Task.Delay(100, ct);
            }

            Check("health-check", status == HealthStatus.Healthy, $"the check reported {status}");

            var throttles = host.Services.GetRequiredService<IThrottleManager>();
            await throttles.SetRateLimitAsync("consumer-rate", new RateLimit(2, TimeSpan.FromHours(1), RateLimitWindow.Fixed), ct);
            var serial = new List<JobId>();
            for (var number = 0; number < 4; number++)
            {
                serial.Add((await jobs.EnqueueAsync(new Serial(number), ct: ct)).JobId);
            }

            var limited = new List<JobId>();
            for (var number = 0; number < 3; number++)
            {
                limited.Add((await jobs.EnqueueAsync(new Limited(number), ct: ct)).JobId);
            }

            var serialStates = new List<JobState?>();
            foreach (var id in serial)
            {
                serialStates.Add((await jobs.WaitForCompletionAsync(id, wait, ct))?.State);
            }

            var limitedStates = new List<JobState?>();
            foreach (var id in limited)
            {
                limitedStates.Add((await jobs.WaitForCompletionAsync(id, TimeSpan.FromSeconds(3), ct))?.State);
            }

            var probeOfThrottles = host.Services.GetRequiredService<ThrottleProbe>();
            Check(
                "throttling",
                serialStates.All(s => s == JobState.Succeeded) && probeOfThrottles.MaxRunning == 1
                    && limitedStates.Count(s => s == JobState.Succeeded) == 2 && limitedStates.Count(s => s == JobState.Enqueued) == 1,
                $"the concurrency key's jobs were {string.Join(", ", serialStates)} with at most {probeOfThrottles.MaxRunning} at once; the rate limit's were {string.Join(", ", limitedStates)}");

            var request = await jobs.EnqueueAsync(new HttpRequestJob { Url = new Uri($"http://127.0.0.1:{port}/consumer-check") }, ct: ct);
            var requested = await jobs.WaitForCompletionAsync(request.JobId, wait, ct);
            var response = await jobs.GetResultAsync<HttpJobResponse>(request.JobId, ct);
            Check(
                "http-jobs",
                requested?.State == JobState.Succeeded && response is { StatusCode: 200, Body: "pong" } && Volatile.Read(ref served) == 1,
                $"the job was {requested?.State}, the response {response?.StatusCode} {response?.Body}, the server served {Volatile.Read(ref served)}");

            // A job in a queue no worker serves, so the queue-depth rule fires for that queue and the Logger channel logs it.
            await jobs.EnqueueAsync(new Probe("parked"), new EnqueueOptions { Queue = "parked" }, ct);
            var alerted = Stopwatch.StartNew();
            while (!alertLog.Subjects.Contains("parked") && alerted.Elapsed < TimeSpan.FromSeconds(60))
            {
                await Task.Delay(100, ct);
            }

            Check("notifications", alertLog.Subjects.Contains("parked"), $"the Logger channel alerted for [{string.Join(", ", alertLog.Subjects)}]");

            var stopped = spans.ToList();
            Check(
                "tracing",
                stopped.Any(s => s.Kind == ActivityKind.Producer && Equals(s.GetTagItem("bellhop.job.name"), "consumer-probe"))
                    && stopped.Any(s => s.Kind == ActivityKind.Consumer && Equals(s.GetTagItem("bellhop.job.name"), "consumer-probe")),
                $"the spans were [{string.Join(", ", stopped.Select(s => $"{s.Kind} {s.DisplayName}"))}]");
            // The probe, four serial jobs, two of the limited ones and the HTTP job.
            Check("metrics", Interlocked.Read(ref succeededCount) == 8, $"bellhop.jobs.succeeded counted {Interlocked.Read(ref succeededCount)}");
        }
        catch (Exception exception)
        {
            Check("run", false, exception.ToString());
        }
        finally
        {
            using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await host.StopAsync(stopping.Token);
        }

        return failed == 0 ? 0 : 1;

        [JobName("consumer-probe")]
        public sealed record Probe(string Text) : IJob<ProbeResult>;

        public sealed record ProbeResult(string Echo, string? ContextJobId);

        public sealed class ProbeHandler(IJobContextAccessor accessor) : IJobHandler<Probe, ProbeResult>
        {
            public Task<ProbeResult> HandleAsync(Probe job, JobContext ctx, CancellationToken ct) =>
                Task.FromResult(new ProbeResult(job.Text, accessor.JobContext?.JobId == ctx.JobId ? ctx.JobId.Value : null));
        }

        [JobName("consumer-serial"), Concurrency("consumer-serial")]
        public sealed record Serial(int Number) : IJob;

        public sealed class SerialHandler(ThrottleProbe probe) : IJobHandler<Serial>
        {
            public Task HandleAsync(Serial job, JobContext ctx, CancellationToken ct) => probe.RunAsync(ct);
        }

        [JobName("consumer-limited"), RateLimit("consumer-rate")]
        public sealed record Limited(int Number) : IJob;

        public sealed class LimitedHandler : IJobHandler<Limited>
        {
            public Task HandleAsync(Limited job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
        }

        public sealed class ThrottleProbe
        {
            private readonly Lock _lock = new();
            private int _running;

            public int MaxRunning { get; private set; }

            public async Task RunAsync(CancellationToken ct)
            {
                lock (_lock)
                {
                    _running++;
                    MaxRunning = Math.Max(MaxRunning, _running);
                }

                try
                {
                    await Task.Delay(100, ct);
                }
                finally
                {
                    lock (_lock)
                    {
                        _running--;
                    }
                }
            }
        }

        // Records the subject of each alert the Logger channel logs.
        public sealed class AlertCapture : ILoggerProvider
        {
            public ConcurrentQueue<string> Subjects { get; } = new();

            public ILogger CreateLogger(string categoryName) => new Capture(this, categoryName);

            public void Dispose()
            {
            }

            private sealed class Capture(AlertCapture owner, string category) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state)
                    where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    if (category == "Bellhop.Notifications" && logLevel == LogLevel.Critical && eventId.Id == 1065
                        && state is IReadOnlyList<KeyValuePair<string, object?>> values)
                    {
                        owner.Subjects.Enqueue(values.FirstOrDefault(v => v.Key == "Subject").Value?.ToString() ?? string.Empty);
                    }
                }
            }
        }
        """;

    // A package that follows .NET's major version has one entry per target, in an ItemGroup labelled with it.
    private static string CentralVersion(string id, string framework) =>
        XDocument.Load(Path.Combine(Repository.Root, "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .Single(e => (string?)e.Attribute("Include") == id && ((string?)e.Parent!.Attribute("Label") ?? framework) == framework)
            .Attribute("Version")!.Value;

    private static List<(string File, int Line, string Severity, string Id)> Reported(string output) =>
        [.. BuildDiagnostic().Matches(output)
            .Select(m => (m.Groups["file"].Value, int.Parse(m.Groups["line"].Value, CultureInfo.InvariantCulture), m.Groups["severity"].Value, m.Groups["id"].Value))
            .Distinct()
            .Order()];

    private static List<string> ResultLines(string output) =>
        [.. output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("PASS ", StringComparison.Ordinal) || l.StartsWith("FAIL ", StringComparison.Ordinal))];

    [GeneratedRegex(@"(?<file>(?:Program|Unnamed)\.cs)\((?<line>\d+),\d+\): (?<severity>warning|error) (?<id>[A-Z]+\d+)")]
    private static partial Regex BuildDiagnostic();
}

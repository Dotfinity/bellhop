using System.Collections.Concurrent;
using Bellhop.Tests;
using Microsoft.Extensions.Logging;

[assembly: AssemblyFixture(typeof(SecretScanFixture))]

namespace Bellhop.Tests;

/// <summary>
/// The suite's secret scan: every test host is configured with canary secrets, and everything it logs, the startup
/// summary included, and every start failure a test reads is scanned for them. A canary found anywhere fails the run.
/// </summary>
/// <remarks>The findings are suite-wide on purpose, so they are static; nothing in the library is.</remarks>
public static class SecretScan
{
    public const string CanaryPassword = "canary-pw-6d1f0b7e";

    public const string CanaryConnectionString =
        "Host=db.internal;Port=5432;Database=jobs;Username=bellhop;Password=" + CanaryPassword;

    /// <summary>The canaries; a connection string is caught by its password even when it is reformatted.</summary>
    public static IReadOnlyList<string> Canaries { get; } = [CanaryPassword, CanaryConnectionString];

    /// <summary>Configuration every test host gets, where a careless dump of configuration would leak it.</summary>
    public static IReadOnlyDictionary<string, string?> CanaryConfiguration { get; } = new Dictionary<string, string?>
    {
        ["ConnectionStrings:Bellhop"] = CanaryConnectionString,
        ["ConnectionStrings:Default"] = CanaryConnectionString,
    };

    /// <summary>What the suite found so far.</summary>
    public static ConcurrentQueue<string> Findings { get; } = new();

    /// <summary>The canaries the text contains.</summary>
    public static IReadOnlyList<string> Find(string? text) =>
        text is null ? [] : Canaries.Where(c => text.Contains(c, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Records a finding for each canary in the text.</summary>
    public static void Scan(string? text, string source, ConcurrentQueue<string>? findings = null)
    {
        foreach (var canary in Find(text))
        {
            (findings ?? Findings).Enqueue($"{source} contains the canary secret \"{canary}\": {text}");
        }
    }

    /// <summary>Scans a host's start failure, as an operator reads it.</summary>
    public static void Scan(Exception exception) => Scan(exception.ToString(), $"The start failure {exception.GetType().Name}");
}

/// <summary>Fails the test run when any test host leaked a canary secret.</summary>
public sealed class SecretScanFixture : IDisposable
{
    public void Dispose()
    {
        if (!SecretScan.Findings.IsEmpty)
        {
            throw new InvalidOperationException(
                $"{SecretScan.Findings.Count} secret(s) found in logs or start failures:{Environment.NewLine}" +
                string.Join(Environment.NewLine, SecretScan.Findings));
        }
    }
}

/// <summary>Scans every entry a host logs, with its exception, for the canary secrets.</summary>
public sealed class SecretScanningLoggerProvider(ConcurrentQueue<string>? findings = null) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ScanningLogger(categoryName, findings);

    public void Dispose()
    {
    }

    private sealed class ScanningLogger(string category, ConcurrentQueue<string>? findings) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var source = $"The log entry {eventId.Id} {eventId.Name} of {category}";
            SecretScan.Scan(formatter(state, exception), source, findings);
            SecretScan.Scan(exception?.ToString(), source, findings);
        }
    }
}

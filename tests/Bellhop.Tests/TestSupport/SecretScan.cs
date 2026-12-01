using System.Collections.Concurrent;
using Bellhop.Tests.TestSupport;

[assembly: AssemblyFixture(typeof(SecretScanFixture))]

namespace Bellhop.Tests.TestSupport;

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

    /// <summary>The value of an HTTP job's header marked sensitive, which no log line and no dashboard response may show.</summary>
    public const string CanaryHeaderValue = "canary-hdr-5e3a9d";

    /// <summary>The canaries; a connection string is caught by its password even when it is reformatted.</summary>
    public static IReadOnlyList<string> Canaries { get; } = [CanaryPassword, CanaryConnectionString, CanaryHeaderValue];

    /// <summary>Configuration every test host gets, where a careless dump of configuration would leak it.</summary>
    public static IReadOnlyDictionary<string, string?> CanaryConfiguration { get; } = new Dictionary<string, string?>
    {
        ["ConnectionStrings:Bellhop"] = CanaryConnectionString,
        ["ConnectionStrings:Default"] = CanaryConnectionString,
    };

    /// <summary>What the suite found so far.</summary>
    public static ConcurrentQueue<string> Findings { get; } = new();

    /// <summary>The canaries the text contains.</summary>
    public static IReadOnlyList<string> Find(string? text) => Find(text, Canaries);

    /// <summary>The given secrets the text contains, searched for as the canaries are.</summary>
    public static IReadOnlyList<string> Find(string? text, IEnumerable<string> secrets) =>
        text is null ? [] : secrets.Where(c => text.Contains(c, StringComparison.OrdinalIgnoreCase)).ToList();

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

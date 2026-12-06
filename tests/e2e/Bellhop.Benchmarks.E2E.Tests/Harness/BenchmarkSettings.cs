using Npgsql;
using StackExchange.Redis;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// The harness's settings, read from environment variables. A class rather than a record so no generated ToString can
/// print the connection strings, which must never reach results, logs or messages.
/// </summary>
public sealed class BenchmarkSettings
{
    public const string ModeVariable = "BELLHOP_BENCHMARK";
    public const string PostgresVariable = "BELLHOP_BENCH_POSTGRES";
    public const string RedisVariable = "BELLHOP_BENCH_REDIS";
    public const string ResultsVariable = "BELLHOP_BENCH_RESULTS";
    public const string DefaultResultsDirectory = "benchmark-results";

    private const string _redacted = "***";

    /// <summary>
    /// Variables that describe the run and are recorded verbatim when set: the host and its confinement, the server
    /// images and location, the commit, and what GitHub Actions says about its runner.
    /// </summary>
    public static IReadOnlyList<string> DescriptiveVariables { get; } =
    [
        "BELLHOP_BENCH_HOST",
        "BELLHOP_BENCH_POSTGRES_IMAGE",
        "BELLHOP_BENCH_REDIS_IMAGE",
        "BELLHOP_BENCH_SERVER_LOCATION",
        "BELLHOP_BENCH_COMMIT",
        "GITHUB_ACTIONS",
        "RUNNER_ENVIRONMENT",
        "RUNNER_OS",
        "ImageOS",
        "ImageVersion",
        "GITHUB_SHA",
        "GITHUB_RUN_ID",
    ];

    private readonly string? _postgres;
    private readonly string? _redis;

    private BenchmarkSettings(
        BenchmarkMode mode, string? postgres, string? redis, string resultsDirectory, IReadOnlyDictionary<string, string> descriptive)
    {
        Mode = mode;
        _postgres = postgres;
        _redis = redis;
        ResultsDirectory = resultsDirectory;
        Descriptive = descriptive;
    }

    public BenchmarkMode Mode { get; }

    /// <summary>Where result files go: <see cref="ResultsVariable"/>, or benchmark-results under the current directory.</summary>
    public string ResultsDirectory { get; }

    /// <summary>The <see cref="DescriptiveVariables"/> that are set, by name.</summary>
    public IReadOnlyDictionary<string, string> Descriptive { get; }

    /// <summary>Reads the settings through <paramref name="variable"/>, which returns null for an unset variable.</summary>
    /// <exception cref="InvalidOperationException"><see cref="ModeVariable"/> is neither empty, short nor full.</exception>
    public static BenchmarkSettings Read(Func<string, string?> variable, string currentDirectory)
    {
        ArgumentNullException.ThrowIfNull(variable);
        ArgumentNullException.ThrowIfNull(currentDirectory);

        var results = variable(ResultsVariable);
        var descriptive = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in DescriptiveVariables)
        {
            if (variable(name) is { Length: > 0 } value)
            {
                descriptive[name] = value;
            }
        }

        return new BenchmarkSettings(
            ParseMode(variable(ModeVariable)),
            NullIfBlank(variable(PostgresVariable)),
            NullIfBlank(variable(RedisVariable)),
            string.IsNullOrWhiteSpace(results) ? Path.Combine(currentDirectory, DefaultResultsDirectory) : results,
            descriptive);
    }

    /// <summary>Reads <see cref="ModeVariable"/>'s value: empty or unset is <see cref="BenchmarkMode.Off"/>.</summary>
    /// <exception cref="InvalidOperationException">The value is neither empty, short nor full.</exception>
    public static BenchmarkMode ParseMode(string? value) => value?.Trim() switch
    {
        null or "" => BenchmarkMode.Off,
        "short" => BenchmarkMode.Short,
        "full" => BenchmarkMode.Full,
        _ => throw new InvalidOperationException(
            $"{ModeVariable} is \"{value}\"; set it to short (a few seconds per measure) or full (the real measurement), or leave it unset to skip the benchmarks."),
    };

    /// <summary>The PostgreSQL connection string.</summary>
    /// <exception cref="InvalidOperationException"><see cref="PostgresVariable"/> is not set.</exception>
    public string RequirePostgres() => _postgres ?? throw Missing(PostgresVariable, "an Npgsql connection string for a user that may create schemas");

    /// <summary>The Redis connection string.</summary>
    /// <exception cref="InvalidOperationException"><see cref="RedisVariable"/> is not set.</exception>
    public string RequireRedis() => _redis ?? throw Missing(RedisVariable, "a StackExchange.Redis connection string");

    /// <summary>
    /// The text with the connection strings, and the passwords in them, replaced by "***". The store clients keep both
    /// out of their messages; this guards a record the run publishes against one that does not.
    /// </summary>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var secret in Secrets())
        {
            text = text.Replace(secret, _redacted, StringComparison.Ordinal);
        }

        return text;
    }

    /// <summary>The descriptive variable's value, or null when it is not set.</summary>
    public string? Describe(string name) => Descriptive.TryGetValue(name, out var value) ? value : null;

    // Whole strings first, so a password inside one does not leave the rest of it behind.
    private IEnumerable<string> Secrets()
    {
        string?[] secrets = [_postgres, _redis, PostgresPassword(_postgres), RedisPassword(_redis)];
        return secrets.OfType<string>().Where(s => s.Length > 0);
    }

    private static string? PostgresPassword(string? connectionString)
    {
        if (connectionString is null)
        {
            return null;
        }

        try
        {
            return new NpgsqlConnectionStringBuilder(connectionString).Password;
        }
        catch (ArgumentException)
        {
            // Unparseable, so no connection was made with it and no message can quote its password apart from it.
            return null;
        }
    }

    private static string? RedisPassword(string? connectionString)
    {
        if (connectionString is null)
        {
            return null;
        }

        try
        {
            return ConfigurationOptions.Parse(connectionString).Password;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static InvalidOperationException Missing(string variable, string what) =>
        new($"This measure needs a server: set {variable} to {what}.");

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// A store's conformance classes as its own test project derives them, with the files they run on, which an app under
/// Apps builds against the packed packages. SQL Server's, SQLite's and Redis's fixtures and adapters reach the store's
/// internals, so unlike PostgreSQL's they cannot be compiled into the store author's app: each runs in an app of its own.
/// </summary>
/// <param name="App">The app's folder under Apps, and its name.</param>
/// <param name="Project">
/// The app's project file, named as the store's test project, as the package shows the store's internals to that assembly.
/// </param>
/// <param name="Sources">The folder beside the app that the harness copies the files to, and the project compiles.</param>
/// <param name="ClassFolder">The folder of the store's test project that holds its conformance classes.</param>
/// <param name="ClassPattern">The conformance classes' files in it.</param>
/// <param name="Namespace">The conformance classes' namespace.</param>
/// <param name="Support">The files of the store's test project the classes run on, relative to it.</param>
/// <param name="CoreSupport">The files of the core tests' TestSupport folder they use too.</param>
/// <param name="RepositoryFiles">
/// The repository's files the classes read as they run, from the folder above them that holds a Bellhop.slnx.
/// </param>
internal sealed record StoreSuite(
    string App,
    string Project,
    string Sources,
    string ClassFolder,
    string ClassPattern,
    string Namespace,
    IReadOnlyList<string> Support,
    IReadOnlyList<string> CoreSupport,
    IReadOnlyList<string> RepositoryFiles)
{
    private static readonly string[] _secretScan = ["SecretScan.cs", "SecretScanFixture.cs"];

    /// <summary>The store's test project under tests/integration/.</summary>
    public string TestProject => Path.GetFileNameWithoutExtension(Project);

    /// <summary>The suite of <paramref name="store"/>; the in-memory store and PostgreSQL have none, as the conformance app runs theirs.</summary>
    public static StoreSuite For(ScenarioStore store) => store switch
    {
        ScenarioStore.SqlServer => new(
            "ConformanceSqlServer",
            "Bellhop.SqlServer.Integration.Tests.csproj",
            "SqlServerSuite",
            "Conformance",
            "*Conformance*Tests.cs",
            "Bellhop.SqlServer.Tests.Conformance",
            InTestSupport("Polling", "SchemaSnapshot", "SqlServerConformanceStore", "SqlServerConformanceStore.Server", "SqlServerServer", "TestDatabase"),
            _secretScan,
            []),
        ScenarioStore.Sqlite => new(
            "ConformanceSqlite",
            "Bellhop.Sqlite.Integration.Tests.csproj",
            "SqliteSuite",
            "Conformance",
            "*.cs",
            "Bellhop.Sqlite.Tests.Conformance",
            InTestSupport("SqliteConformanceStore", "SqliteTestDatabase"),
            [],
            []),
        ScenarioStore.Redis => new(
            "ConformanceRedis",
            "Bellhop.Redis.Integration.Tests.csproj",
            "RedisSuite",
            "Conformance",
            "*.cs",
            "Bellhop.Redis.Tests.Conformance",
            InTestSupport(
                "AttributedLine", "Docker", "GenerationHash", "HashSlots", "KeyLayout", "KeyPattern", "MonitorLine", "MonitorRecorder",
                "Polling", "RecordingChecks", "RecordingRules", "RedisAclGrants", "RedisConformanceStore", "RedisServer",
                "RedisServer.Topologies", "RedisTarget", "RedisTestScope", "RedisTopology", "RepositoryFiles", "ResetHash",
                "RunningCounters", "TestCertificates", "ThrottleIndexes"),
            _secretScan,
            ["docs/redis-key-layout.md"]),
        _ => throw new ArgumentOutOfRangeException(nameof(store), store, "The conformance app runs this store's suite."),
    };

    private static string[] InTestSupport(params string[] types) => [.. types.Select(t => Path.Combine("TestSupport", t + ".cs"))];
}

using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

namespace Bellhop.Acceptance.Tests.Setup;

/// <summary>
/// The conformance suite, consumed as a store author consumes it: a test project built outside the repository against the
/// packed Bellhop.Storage.Conformance and Bellhop.PostgreSql packages, with a test class for every suite of the package on
/// the in-memory store and on PostgreSQL, run to the end. Every test passes on each store, and the only skips are the
/// capability checks that do not apply to it.
/// </summary>
/// <remarks>
/// The theory below does the same on each store <see cref="ScenarioStores"/> selects: the in-memory store and
/// PostgreSQL in that project, and SQL Server, SQLite and Redis each in a project that builds the store's own
/// conformance classes against the packed packages (<see cref="StoreSuite"/>). It records what ran in the store's
/// record.md.
/// </remarks>
public sealed class ConformanceSuiteFromPackagesTests(DemoApps apps)
{
    private const string _suites = "Bellhop.Storage.Conformance";
    private const string _app = "AcceptanceConformance";

    // The servers the apps' fixtures take, as their own tests do.
    private const string _postgresVariable = "BELLHOP_CONFORMANCE_POSTGRES";
    private const string _sqlServerVariable = "BELLHOP_SQLSERVER";
    private const string _redisVariable = "BELLHOP_REDIS";

    // The suite's test cases (facts and theory rows) as the repository's runs of it count them, on each store.
    private const int _suiteCases = 409;

    // Each store's skips, as class.test: the capability checks that do not apply to it.
    private static readonly Dictionary<string, string[]> _skips = new(StringComparer.Ordinal)
    {
        ["InMemory"] =
        [
            "CapabilityTests.AJobCreatedInATransaction_ExistsOnlyOnceTheTransactionCommits",
            "CapabilityTests.AJobCreatedInATransactionThatRollsBack_LeavesNothing_AndItsKeyIsFree",
            "CapabilityTests.AWaitForWork_EndsWhenAnotherNodeCreatesAJob",
        ],
        ["Postgres"] =
        [
            "CapabilityTests.CreatingInATransaction_WithoutTheCapability_IsNotSupported_AndStoresNothing",
            "CapabilityTests.AWaitForWork_WithoutPushNotifications_EndsOnlyWhenItIsCancelled",
        ],
        ["SqlServer"] =
        [
            "CapabilityConformanceTests.CreatingInATransaction_WithoutTheCapability_IsNotSupported_AndStoresNothing",
            "CapabilityConformanceTests.AWaitForWork_EndsWhenAnotherNodeCreatesAJob",
            "CapabilityConformanceReadCommittedSnapshotTests.CreatingInATransaction_WithoutTheCapability_IsNotSupported_AndStoresNothing",
            "CapabilityConformanceReadCommittedSnapshotTests.AWaitForWork_EndsWhenAnotherNodeCreatesAJob",
        ],
        ["Sqlite"] =
        [
            "SqliteCapabilityConformanceTests.CreatingInATransaction_WithoutTheCapability_IsNotSupported_AndStoresNothing",
            "SqliteCapabilityConformanceTests.AWaitForWork_EndsWhenAnotherNodeCreatesAJob",
        ],
        ["Redis"] =
        [
            "CapabilityConformanceTests.AJobCreatedInATransaction_ExistsOnlyOnceTheTransactionCommits",
            "CapabilityConformanceTests.AJobCreatedInATransactionThatRollsBack_LeavesNothing_AndItsKeyIsFree",
            "CapabilityConformanceTests.AWaitForWork_WithoutPushNotifications_EndsOnlyWhenItIsCancelled",
        ],
    };

    private static CancellationToken Ct => AcceptanceRun.Ct;

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-43")]
    public async Task TheSuite_FromThePackedPackages_PassesOnTheInMemoryStore_AndOnPostgreSql()
    {
        AcceptanceRun.RequireEnabled();
        var records = AcceptanceRun.RecordsDirectory("conformance-suite");
        var app = await apps.GetConformanceAsync();

        (await app.PackageReferencesAsync()).Should().BeEquivalentTo([_suites, "Bellhop.PostgreSql", "xunit.v3"], "a store author's project needs only the suite, its store and xUnit");
        var resolved = app.Dependencies().Packages.Where(p => p.Id.StartsWith("Bellhop", StringComparison.Ordinal)).ToList();
        resolved.Select(p => p.Id).Distinct().Should().BeEquivalentTo(["Bellhop", "Bellhop.PostgreSql", _suites]);
        resolved.Should().AllSatisfy(p => p.Version.Should().Be(apps.Version, "{0} is the packed one", p.Id));
        await File.WriteAllTextAsync(Path.Combine(records, "packages.txt"), await app.ListPackagesAsync(), Ct);

        await using var postgres = await ClockedPostgres.StartAsync();
        await RequireSuitePassesAsync(apps, app, postgres, records, new Dictionary<string, string>(), ["InMemory", "Postgres"]);
    }

    // Not tagged with the item CI's acceptance job selects to run the fact above: this theory runs SQL Server too unless
    // BELLHOP_ACCEPTANCE_STORES leaves it out.
    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "TECH-43")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    [Trait("Req", "TECH-70")]
    public async Task TheSuite_FromThePackedPackages_PassesOnTheStore(ScenarioStore store)
    {
        AcceptanceRun.RequireEnabled();
        var clock = Stopwatch.StartNew();
        var name = store.ToString();
        // Another Redis image's records go beside the default image's, which keep their names.
        var suffix = store == ScenarioStore.Redis && UpgradeStore.RedisImageSuffix is { } image ? "-" + image : "";
        var records = AcceptanceRun.RecordsDirectory($"conformance-suite-{name.ToLowerInvariant()}{suffix}");
        var shared = store is ScenarioStore.InMemory or ScenarioStore.Postgres;
        var app = shared ? await apps.GetConformanceAsync() : await apps.GetStoreSuiteAsync(store);
        var ns = shared ? $"{_app}.{name}" : StoreSuite.For(store).Namespace;
        await using var server = store switch
        {
            ScenarioStore.Postgres => await UpgradeStore.StartPostgresAsync(),
            ScenarioStore.SqlServer => await UpgradeStore.StartSqlServerAsync(),
            ScenarioStore.Redis => await UpgradeStore.StartRedisAsync(),
            _ => null,
        };

        var record = RunRecord.Start(
            records,
            $"conformance suite on {name}",
            [
                $"Store: {name} ({server?.Description ?? (store == ScenarioStore.Sqlite ? "a database file of its own for each test, in the temporary folder" : "in the test process")})",
                $"Bellhop: {apps.Version}, the packed packages",
                $"App: {Path.GetFileNameWithoutExtension(app.Project)}, its suite classes in {ns}",
                $"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), {RuntimeInformation.FrameworkDescription}",
            ]);
        try
        {
            var package = store switch
            {
                ScenarioStore.SqlServer => "Bellhop.SqlServer",
                ScenarioStore.Sqlite => "Bellhop.Sqlite",
                ScenarioStore.Redis => "Bellhop.Redis",
                _ => "Bellhop.PostgreSql",
            };
            await record.StepAsync("Packages", "TECH-105: the app references only the suite, the store's package and xUnit, and resolves the packed Bellhop packages", async observed =>
            {
                var references = await app.PackageReferencesAsync();
                var resolved = app.Dependencies().Packages.Where(p => p.Id.StartsWith("Bellhop", StringComparison.Ordinal)).ToList();
                observed.Add($"references {string.Join(", ", references)}");
                observed.Add($"resolves {string.Join(", ", resolved.Select(p => $"{p.Id} {p.Version}").Distinct())}");
                await File.WriteAllTextAsync(Path.Combine(records, "packages.txt"), await app.ListPackagesAsync(), Ct);
                references.Should().BeEquivalentTo([_suites, package, "xunit.v3"]);
                resolved.Select(p => p.Id).Distinct().Should().BeEquivalentTo(["Bellhop", package, _suites]);
                resolved.Should().AllSatisfy(p => p.Version.Should().Be(apps.Version, "{0} is the packed one", p.Id));
            });

            await record.StepAsync("Suite", "TECH-105, TECH-31, TECH-32, TECH-45: every suite of the package runs, every test passes, and the only skips are capability checks that do not apply", async observed =>
            {
                var variables = new Dictionary<string, string>();
                switch (store)
                {
                    case ScenarioStore.Postgres:
                        variables[_postgresVariable] = server!.ConnectionString;
                        break;
                    case ScenarioStore.SqlServer:
                        // A login that may create databases, on master, as the SQL Server tests' fixture takes it.
                        variables[_sqlServerVariable] = new SqlConnectionStringBuilder(server!.ConnectionString) { InitialCatalog = "master" }.ConnectionString;
                        break;
                    case ScenarioStore.Redis:
                        variables[_redisVariable] = server!.ConnectionString;
                        break;
                }

                var namespaces = new Dictionary<string, string> { [name] = ns };
                var (tests, failure, classes) = await RunSuiteAsync(apps, app, namespaces, variables, server?.Password is { } password ? [password] : [], records);
                var skipped = tests.Where(t => t.Result == "Skip").Select(t => t.Name).ToList();
                observed.Add($"{classes.Count} classes for {classes.Select(c => c.Suite).Distinct().Count()} suites");
                observed.Add($"{tests.Count} tests ran: {tests.Count(t => t.Result == "Pass")} passed, {skipped.Count} skipped, {tests.Count(t => t.Result == "Fail")} failed");
                observed.Add($"skipped: {string.Join(", ", skipped)}");
                RequirePassed(tests, failure, classes, [name]);
            });
        }
        finally
        {
            record.End(clock.Elapsed);
        }

        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }

    /// <summary>
    /// Runs the conformance app's tests of <paramref name="stores"/>, the PostgreSQL ones on <paramref name="postgres"/>,
    /// with <paramref name="variables"/> added to its environment, and fails unless the app runs every suite of the
    /// package on each of those stores and every test passes, with the only skips the capability checks that do not
    /// apply to the store. The run's output and results are kept in <paramref name="records"/>.
    /// </summary>
    internal static async Task RequireSuitePassesAsync(
        DemoApps apps, BuiltApp app, ClockedPostgres postgres, string records, IReadOnlyDictionary<string, string> variables, IReadOnlyList<string> stores)
    {
        var environment = new Dictionary<string, string>(variables) { [_postgresVariable] = postgres.ConnectionString() };
        var namespaces = stores.ToDictionary(s => s, s => $"{_app}.{s}");
        var (tests, failure, classes) = await RunSuiteAsync(apps, app, namespaces, environment, [postgres.Password], records);
        RequirePassed(tests, failure, classes, stores);
    }

    // Each store's classes are those of its namespace (namespaces: store to namespace) that derive from a suite of the
    // package; the run is limited to those namespaces. Fails unless every suite has a class on each store and no secret
    // reaches the run's output or results.
    private static async Task<(IReadOnlyList<TestResult> Tests, Exception? Failure, IReadOnlyList<(string Store, string Class, string Suite)> Classes)> RunSuiteAsync(
        DemoApps apps,
        BuiltApp app,
        IReadOnlyDictionary<string, string> namespaces,
        IReadOnlyDictionary<string, string> variables,
        IReadOnlyList<string> secrets,
        string records)
    {
        // A suite added to the package later fails here until the app runs it on every store.
        var packed = Path.Combine(app.Environment["NUGET_PACKAGES"], _suites.ToLowerInvariant(), apps.Version.ToLowerInvariant(), "lib", "net10.0", $"{_suites}.dll");
        var suites = PublicSuites(packed);
        suites.Should().NotBeEmpty();
        var classes = (
            from c in AppClasses(app.Assembly)
            from n in namespaces
            where c.Namespace == n.Value && suites.Contains(c.Suite)
            select (Store: n.Key, c.Class, c.Suite)).ToList();
        foreach (var store in namespaces.Keys)
        {
            classes.Where(c => c.Store == store).Select(c => c.Suite).Distinct().Should().BeEquivalentTo(suites, "the app runs every suite of the package on {0}", store);
        }

        var results = Path.Combine(records, "results.xml");
        var (failure, output) = await RunAsync(app, variables, namespaces.Values, results);
        var xml = File.Exists(results) ? await File.ReadAllTextAsync(results, Ct) : "";

        // Only whether they hold one is shown: a message with the text would show the password.
        foreach (var secret in secrets)
        {
            output.Contains(secret, StringComparison.Ordinal).Should().BeFalse("the run's output never holds the server's password");
            xml.Contains(secret, StringComparison.Ordinal).Should().BeFalse("the run's results never hold the server's password");
        }

        await File.WriteAllTextAsync(Path.Combine(records, "output.txt"), output, Ct);
        xml.Should().NotBeEmpty("the run writes its results");
        return ([.. XDocument.Parse(xml).Descendants("test").Select(t => TestResult.Read(t, namespaces))], failure, classes);
    }

    private static void RequirePassed(
        IReadOnlyList<TestResult> tests, Exception? failure, IReadOnlyList<(string Store, string Class, string Suite)> classes, IReadOnlyList<string> stores)
    {
        tests.Where(t => t.Result == "Fail").Select(t => $"{t.Store}.{t.Name}: {t.Reason}").Should().BeEmpty("every test passes on each store");
        failure.Should().BeNull("the run ends with success");

        tests.Select(t => t.Store).Distinct().Should().BeEquivalentTo(stores, "the run runs the tests of those stores only");
        foreach (var store in stores)
        {
            var run = tests.Where(t => t.Store == store).ToList();
            run.Should().HaveCountGreaterThanOrEqualTo(_suiteCases, "{0} runs every case of the suite that the repository's runs do", store);
            run.Where(t => t.Result == "Skip").Select(t => t.Name).Should().BeEquivalentTo(_skips[store], "{0} skips only the checks of capabilities it does not have, or has", store);
            run.Select(t => t.Class).Distinct().Should().BeEquivalentTo(classes.Where(c => c.Store == store).Select(c => c.Class), "every class of {0} runs tests", store);
        }
    }

    // The test project's own results file; a failed run's output comes back with the failure, as it holds the failures.
    private static async Task<(Exception? Failure, string Output)> RunAsync(
        BuiltApp app, IReadOnlyDictionary<string, string> variables, IEnumerable<string> namespaces, string results)
    {
        var environment = new Dictionary<string, string>(app.Environment);
        foreach (var (name, value) in variables)
        {
            environment[name] = value;
        }

        try
        {
            var output = await CommandLine.RunAsync(
                CommandLine.DotNet,
                [app.Assembly, "-noAutoReporters", "-noColor", "-noLogo", "-result-xml", results, .. namespaces.SelectMany(n => new[] { "-namespace", n })],
                app.Directory,
                environment,
                TimeSpan.FromMinutes(20));
            return (null, output);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
        {
            return (exception, exception.Message);
        }
    }

    // The package's public abstract suites: every type that derives, at any depth, from StoreConformance.
    private static IReadOnlyList<string> PublicSuites(string assembly)
    {
        using var reader = new PEReader(File.OpenRead(assembly));
        var metadata = reader.GetMetadataReader();
        var suites = new List<string>();
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            var attributes = type.Attributes;
            if ((attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public
                || !attributes.HasFlag(TypeAttributes.Abstract)
                || attributes.HasFlag(TypeAttributes.Interface))
            {
                continue;
            }

            for (var baseType = type.BaseType; baseType.Kind == HandleKind.TypeDefinition;)
            {
                var definition = metadata.GetTypeDefinition((TypeDefinitionHandle)baseType);
                if (metadata.GetString(definition.Namespace) == _suites && metadata.GetString(definition.Name) == "StoreConformance")
                {
                    suites.Add(metadata.GetString(type.Name));
                    break;
                }

                baseType = definition.BaseType;
            }
        }

        return suites;
    }

    // The app's classes that derive from a type of the package, with their namespace.
    private static IReadOnlyList<(string Namespace, string Class, string Suite)> AppClasses(string assembly)
    {
        using var reader = new PEReader(File.OpenRead(assembly));
        var metadata = reader.GetMetadataReader();
        var classes = new List<(string, string, string)>();
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            if (type.BaseType.Kind == HandleKind.TypeReference
                && metadata.GetTypeReference((TypeReferenceHandle)type.BaseType) is var baseType
                && metadata.GetString(baseType.Namespace) is var ns
                && (ns == _suites || ns.StartsWith(_suites + ".", StringComparison.Ordinal)))
            {
                classes.Add((metadata.GetString(type.Namespace), metadata.GetString(type.Name), metadata.GetString(baseType.Name)));
            }
        }

        return classes;
    }

    // One test of the results file: its store is the one whose namespace holds its class, <namespace>.<class>.
    private sealed record TestResult(string Store, string Class, string Name, string Result, string? Reason)
    {
        public static TestResult Read(XElement test, IReadOnlyDictionary<string, string> namespaces)
        {
            var type = (string?)test.Attribute("type") ?? "";
            var store = namespaces.Where(n => type.StartsWith(n.Value + ".", StringComparison.Ordinal) && !type[(n.Value.Length + 1)..].Contains('.'))
                .Select(n => n.Key).ToList();
            store.Should().ContainSingle("{0} is a class of one store's namespace", type);
            var name = type[(namespaces[store[0]].Length + 1)..];
            return new TestResult(
                store[0],
                name,
                $"{name}.{(string?)test.Attribute("method")}",
                (string?)test.Attribute("result") ?? "",
                ((string?)test.Element("reason") ?? (string?)test.Element("failure")?.Element("message"))?.Split('\n')[0]);
        }
    }
}

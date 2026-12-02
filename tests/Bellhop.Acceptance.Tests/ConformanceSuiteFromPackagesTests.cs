using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;

namespace Bellhop.Acceptance.Tests;

/// <summary>
/// The conformance suite, consumed as a store author consumes it: a test project built outside the repository against the
/// packed Bellhop.Storage.Conformance and Bellhop.PostgreSql packages, with a test class for every suite of the package on
/// the in-memory store and on PostgreSQL, run to the end. Every test passes on each store, and the only skips are the
/// capability checks that do not apply to it.
/// </summary>
public sealed class ConformanceSuiteFromPackagesTests(DemoApps apps)
{
    private const string Suites = "Bellhop.Storage.Conformance";
    private const string App = "AcceptanceConformance";

    // The suite's test cases (facts and theory rows) as the repository's runs of it count them, on each store.
    private const int SuiteCases = 409;

    // Each store's skips: the capability checks that do not apply to it.
    private static readonly Dictionary<string, string[]> Skips = new(StringComparer.Ordinal)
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

        (await app.PackageReferencesAsync()).Should().BeEquivalentTo([Suites, "Bellhop.PostgreSql", "xunit.v3"], "a store author's project needs only the suite, its store and xUnit");
        var resolved = app.Dependencies().Packages.Where(p => p.Id.StartsWith("Bellhop", StringComparison.Ordinal)).ToList();
        resolved.Select(p => p.Id).Distinct().Should().BeEquivalentTo(["Bellhop", "Bellhop.PostgreSql", Suites]);
        resolved.Should().AllSatisfy(p => p.Version.Should().Be(apps.Version, "{0} is the packed one", p.Id));
        await File.WriteAllTextAsync(Path.Combine(records, "packages.txt"), await app.ListPackagesAsync(), Ct);

        await using var postgres = await ClockedPostgres.StartAsync();
        await RequireSuitePassesAsync(apps, app, postgres, records, new Dictionary<string, string>(), ["InMemory", "Postgres"]);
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
        // A suite added to the package later fails here until the app runs it on every store.
        var packed = Path.Combine(app.Environment["NUGET_PACKAGES"], Suites.ToLowerInvariant(), apps.Version.ToLowerInvariant(), "lib", "net10.0", $"{Suites}.dll");
        var suites = PublicSuites(packed);
        suites.Should().NotBeEmpty();
        var classes = AppClasses(app.Assembly);
        foreach (var store in stores)
        {
            classes.Where(c => c.Store == store).Select(c => c.Suite).Should().BeEquivalentTo(suites, "the app runs every suite of the package once on {0}", store);
        }

        var environment = new Dictionary<string, string>(variables) { ["BELLHOP_CONFORMANCE_POSTGRES"] = postgres.ConnectionString() };
        var (failure, output) = await RunAsync(app, environment, stores, Path.Combine(records, "results.xml"));
        var results = File.Exists(Path.Combine(records, "results.xml")) ? await File.ReadAllTextAsync(Path.Combine(records, "results.xml"), Ct) : "";

        // Only whether they hold it is shown: a message with the text would show the password.
        output.Contains(postgres.Password, StringComparison.Ordinal).Should().BeFalse("the run's output never holds the database password");
        results.Contains(postgres.Password, StringComparison.Ordinal).Should().BeFalse("the run's results never hold the database password");
        await File.WriteAllTextAsync(Path.Combine(records, "output.txt"), output, Ct);

        results.Should().NotBeEmpty("the run writes its results");
        var tests = XDocument.Parse(results).Descendants("test").Select(TestResult.Read).ToList();
        tests.Where(t => t.Result == "Fail").Select(t => $"{t.Store}.{t.Name}: {t.Reason}").Should().BeEmpty("every test passes on each store");
        failure.Should().BeNull("the run ends with success");

        tests.Select(t => t.Store).Distinct().Should().BeEquivalentTo(stores, "the run runs the tests of those stores only");
        foreach (var store in stores)
        {
            var run = tests.Where(t => t.Store == store).ToList();
            run.Should().HaveCountGreaterThanOrEqualTo(SuiteCases, "{0} runs every case of the suite that the repository's runs do", store);
            run.Where(t => t.Result == "Skip").Select(t => t.Name).Should().BeEquivalentTo(Skips[store], "{0} skips only the checks of capabilities it does not have, or has", store);
            run.Select(t => t.Class).Distinct().Should().BeEquivalentTo(classes.Where(c => c.Store == store).Select(c => c.Class), "every class of {0} runs tests", store);
        }
    }

    // The test project's own results file; a failed run's output comes back with the failure, as it holds the failures.
    // Each store's tests are in the namespace AcceptanceConformance.<store>.
    private static async Task<(Exception? Failure, string Output)> RunAsync(
        BuiltApp app, IReadOnlyDictionary<string, string> variables, IReadOnlyList<string> stores, string results)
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
                [app.Assembly, "-noAutoReporters", "-noColor", "-noLogo", "-result-xml", results, .. stores.SelectMany(s => new[] { "-namespace", $"{App}.{s}" })],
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
                || (attributes & TypeAttributes.Abstract) == 0
                || (attributes & TypeAttributes.Interface) != 0)
            {
                continue;
            }

            for (var baseType = type.BaseType; baseType.Kind == HandleKind.TypeDefinition;)
            {
                var definition = metadata.GetTypeDefinition((TypeDefinitionHandle)baseType);
                if (metadata.GetString(definition.Namespace) == Suites && metadata.GetString(definition.Name) == "StoreConformance")
                {
                    suites.Add(metadata.GetString(type.Name));
                    break;
                }

                baseType = definition.BaseType;
            }
        }

        return suites;
    }

    // The app's classes that derive from a type of the package: the store is their namespace's last part.
    private static IReadOnlyList<(string Store, string Class, string Suite)> AppClasses(string assembly)
    {
        using var reader = new PEReader(File.OpenRead(assembly));
        var metadata = reader.GetMetadataReader();
        var classes = new List<(string, string, string)>();
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            if (type.BaseType.Kind == HandleKind.TypeReference
                && metadata.GetTypeReference((TypeReferenceHandle)type.BaseType) is var baseType
                && metadata.GetString(baseType.Namespace) == Suites)
            {
                var ns = metadata.GetString(type.Namespace);
                classes.Add((ns[(ns.LastIndexOf('.') + 1)..], metadata.GetString(type.Name), metadata.GetString(baseType.Name)));
            }
        }

        return classes;
    }

    // One test of the results file: its store and class from its class's name, AcceptanceConformance.<store>.<class>.
    private sealed record TestResult(string Store, string Class, string Name, string Result, string? Reason)
    {
        public static TestResult Read(XElement test)
        {
            var type = ((string?)test.Attribute("type") ?? "").Split('.');
            type.Should().HaveCount(3).And.StartWith(App);
            return new TestResult(
                type[1],
                type[2],
                $"{type[2]}.{(string?)test.Attribute("method")}",
                (string?)test.Attribute("result") ?? "",
                ((string?)test.Element("reason") ?? (string?)test.Element("failure")?.Element("message"))?.Split('\n')[0]);
        }
    }
}

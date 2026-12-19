using System.Security;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Bellhop.Acceptance.Tests.TestSupport;
using Bellhop.Docs.Tests.TestSupport;

[assembly: AssemblyFixture(typeof(DemoApps))]

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// The acceptance apps, built once per run when a test first asks for them, outside the repository and against the
/// packed packages: a NuGet config with the packages' folder as the only source of Bellhop packages, and a
/// package folder of the run's own, so no package cached by an earlier pack of the same version is used.
/// </summary>
/// <remarks>
/// The getting-started app is docs/snippets/Bellhop.Docs.GettingStarted's sources, copied unchanged, with Apps/Web's
/// project file and Acceptance/ folder. Two variants change only Program.cs: one without the dashboard line, and the
/// page's split-process web API, which registers the client instead of the worker. <see cref="FromPage"/> is built
/// apart from them, as a reader with only the page would build it: <c>dotnet new web</c>, the page's commands, and the
/// files the page shows at the paths it names. <see cref="Conformance"/>, a store author's test project that runs the
/// conformance suite, is built apart too, with the PostgreSQL adapter's sources from the PostgreSQL tests, and so is each
/// <see cref="StoreSuite"/>: a store's own conformance classes and the files they run on, from its tests. The worker app
/// is also built a second time, in a run folder of its own, against the previous build's packages. <see cref="Upgrade"/>
/// is built apart, once against the packages under test and once, in a run folder of its own, against the release
/// baseline's. <see cref="Scenarios"/>, the scenario run's host, is built apart too.
/// </remarks>
public sealed partial class DemoApps : IAsyncDisposable
{
    public const string Web = "Web";
    public const string WebWithoutDashboard = "WebWithoutDashboard";
    public const string WebClientOnly = "WebClientOnly";
    public const string Worker = "Worker";
    public const string Console = "Console";

    /// <summary>The getting-started page followed from <c>dotnet new web</c>; built by <see cref="GetFromPageAsync"/>.</summary>
    public const string FromPage = "WebFromPage";

    /// <summary>The conformance suite's test project; built by <see cref="GetConformanceAsync"/>.</summary>
    public const string Conformance = "Conformance";

    /// <summary>The upgrade test's app; built by <see cref="GetUpgradeAsync"/> and <see cref="GetBaselineUpgradeAsync"/>.</summary>
    public const string Upgrade = "Upgrade";

    /// <summary>The scenario run's app, which every node of its clusters runs; built by <see cref="GetScenariosAsync"/>.</summary>
    public const string Scenarios = "Scenarios";

    /// <summary>The version suffix the release baseline's packages are packed with.</summary>
    public const string BaselineSuffix = "baseline.1";

    /// <summary>
    /// The files of the PostgreSQL conformance adapter, in tests/integration/Bellhop.PostgreSql.Integration.Tests/TestSupport,
    /// that need only the packages: the conformance app compiles them from a folder next to it, as the PostgreSQL tests
    /// compile them.
    /// </summary>
    public static readonly IReadOnlyList<string> PostgresAdapter = ["PostgresConformanceStore.cs", "FrozenNow.cs", "Polling.cs"];

    // Directory.Packages.props above the run's folder would otherwise pin the reader's package versions.
    private const string _readersBuildProps = """
        <Project>
          <PropertyGroup>
            <ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps>
          </PropertyGroup>
        </Project>

        """;

    private readonly Lock _lock = new();
    private readonly Dictionary<ScenarioStore, Task<BuiltApp>> _storeSuites = [];
    private PackedPackages? _packages;
    private string? _root;
    private Dictionary<string, string> _environment = [];
    private Task? _prepared;
    private Task<IReadOnlyDictionary<string, BuiltApp>>? _apps;
    private Task<BuiltApp>? _fromPage;
    private Task<BuiltApp>? _conformance;
    private Task<(PreviousPackages, BuiltApp)>? _previous;
    private string? _previousRoot;
    private Task<BuiltApp>? _upgrade;
    private Task<BuiltApp>? _scenarios;
    private Task<(PreviousPackages, BuiltApp)>? _baselineUpgrade;
    private Task<PreviousPackages>? _baselinePackages;
    private string? _baselineRoot;

    public static string AppsSource => Path.Combine(Repository.Root, "tests", "e2e", "Bellhop.Acceptance.E2E.Tests", "Apps");

    public static string GettingStartedSource => Path.Combine(Repository.Root, "docs", "snippets", "Bellhop.Docs.GettingStarted");

    /// <summary>The version every packed package has.</summary>
    public string Version { get; private set; } = "";

    /// <summary>The app of that name; the first call builds them all, and a failed build fails every later call too.</summary>
    internal async Task<BuiltApp> GetAsync(string name)
    {
        Task<IReadOnlyDictionary<string, BuiltApp>> apps;
        lock (_lock)
        {
            apps = _apps ??= Task.Run(BuildAllAsync);
        }

        return (await apps)[name];
    }

    /// <summary>
    /// The project a reader makes from the getting-started page, built the first time a test asks for it. A page that a
    /// reader cannot follow fails this call, and only the tests that make it.
    /// </summary>
    internal Task<BuiltApp> GetFromPageAsync()
    {
        lock (_lock)
        {
            return _fromPage ??= Task.Run(BuildFromPageAsync);
        }
    }

    /// <summary>
    /// The conformance suite's test project, built the first time a test asks for it: a failed build fails only the tests
    /// that run it.
    /// </summary>
    internal Task<BuiltApp> GetConformanceAsync()
    {
        lock (_lock)
        {
            return _conformance ??= Task.Run(BuildConformanceAsync);
        }
    }

    /// <summary>
    /// The app that runs <paramref name="store"/>'s own conformance classes (<see cref="StoreSuite.For"/>), built the first
    /// time a test asks for it: a failed build fails only the tests that run it.
    /// </summary>
    internal Task<BuiltApp> GetStoreSuiteAsync(ScenarioStore store)
    {
        var suite = StoreSuite.For(store);
        lock (_lock)
        {
            if (!_storeSuites.TryGetValue(store, out var app))
            {
                app = Task.Run(() => BuildStoreSuiteAsync(suite));
                _storeSuites.Add(store, app);
            }

            return app;
        }
    }

    /// <summary>
    /// The worker app built against the packages of the build before this one (<see cref="PreviousPackages"/>), packed
    /// and built the first time a test asks for it, in a run folder of its own: a failed pack or build fails only the
    /// tests that run it.
    /// </summary>
    internal Task<(PreviousPackages Packages, BuiltApp Worker)> GetPreviousWorkerAsync()
    {
        lock (_lock)
        {
            return _previous ??= Task.Run(BuildPreviousWorkerAsync);
        }
    }

    /// <summary>
    /// The upgrade app built against the packages under test, the first time a test asks for it: a failed build fails
    /// only the tests that run it.
    /// </summary>
    internal Task<BuiltApp> GetUpgradeAsync()
    {
        lock (_lock)
        {
            return _upgrade ??= Task.Run(BuildUpgradeAsync);
        }
    }

    /// <summary>
    /// The scenario app built against the packages under test, the first time a test asks for it: a failed build fails only the
    /// tests that run it.
    /// </summary>
    internal Task<BuiltApp> GetScenariosAsync()
    {
        lock (_lock)
        {
            return _scenarios ??= Task.Run(BuildScenariosAsync);
        }
    }

    /// <summary>
    /// The upgrade app built against the release baseline's packages (<see cref="ReleaseBaseline"/>), packed with the
    /// suffix <see cref="BaselineSuffix"/> and built the first time a test asks for it, in a run folder of its own: a failed
    /// pack or build fails only the tests that run it.
    /// </summary>
    internal Task<(PreviousPackages Packages, BuiltApp App)> GetBaselineUpgradeAsync()
    {
        lock (_lock)
        {
            return _baselineUpgrade ??= Task.Run(BuildBaselineUpgradeAsync);
        }
    }

    /// <summary>
    /// Every package of the release baseline (<see cref="ReleaseBaseline"/>), packed with the suffix
    /// <see cref="BaselineSuffix"/> the first time a test asks for them, in a run folder of their own.
    /// </summary>
    internal Task<PreviousPackages> GetBaselinePackagesAsync()
    {
        lock (_lock)
        {
            return _baselinePackages ??= Task.Run(PackBaselineAsync);
        }
    }

    /// <summary>
    /// Sets the page project's connection string as the page does, with its <c>dotnet user-secrets set</c> command and
    /// <paramref name="connectionString"/> in place of the page's placeholder.
    /// </summary>
    /// <remarks>
    /// The project and its one user secret are shared by the run, so only one test may start it in Development; the
    /// others give it the connection string in its environment.
    /// </remarks>
    internal async Task SetPageConnectionStringAsync(string connectionString)
    {
        var app = await GetFromPageAsync();
        var command = Page().Setup.Single(c => c is ["dotnet", "user-secrets", "set", "ConnectionStrings:Default", _]);
        // A failure's message holds the command line and the output, and both hold the password, so only its kind is kept.
        try
        {
            await CommandLine.RunAsync(CommandLine.DotNet, [.. command.Skip(1).SkipLast(1), connectionString], app.Directory, app.Environment);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
        {
#pragma warning disable MA0054 // The caught exception's message holds the password.
            throw new InvalidOperationException(
                $"The page's dotnet user-secrets set command failed ({exception.GetType().Name}) with the run's connection string; its command line and output hold the password, so they are not shown.");
#pragma warning restore MA0054
        }
    }

    /// <summary>The getting-started page as the docs tests read it.</summary>
    internal static GettingStartedPage Page() =>
        GettingStartedPage.Read(File.ReadAllText(Path.Combine(Repository.Root, GettingStartedPage.PagePath)));

    /// <summary>The getting-started Program.cs without its dashboard line.</summary>
    public static string WithoutDashboard(string program) => ReplaceOnce(program, DashboardLine(), "");

    /// <summary>The getting-started Program.cs as the page's split-process web API: the client instead of the worker.</summary>
    public static string ClientOnly(string program) => ReplaceOnce(program, AddWorker(), "bellhop.AddClient();");

    public ValueTask DisposeAsync()
    {
        _packages?.Dispose();
        foreach (var root in new[] { _root, _previousRoot, _baselineRoot })
        {
            if (root is not null && Directory.Exists(root))
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                }
                catch (IOException)
                {
                    // A build server can still hold a file; the directory is in the temp folder.
                }
                catch (UnauthorizedAccessException)
                {
                    // As above.
                }
            }
        }

        return ValueTask.CompletedTask;
    }

    // The packages, the run's folder with its NuGet config, and the environment every dotnet command of the run has.
    private Task PrepareAsync()
    {
        lock (_lock)
        {
            return _prepared ??= Task.Run(async () =>
            {
                _packages = new PackedPackages();
                Version = _packages.Packages.Values.Single(p => p.Id == "Bellhop").Version;
                _root = Directory.CreateTempSubdirectory("bellhop-acceptance-").FullName;
                _environment = await PrepareRootAsync(_root, _packages.Directory, Version);
            });
        }
    }

    // The apps' sources in the run folder, with the files that build them against the packages in packagesDirectory, and
    // the environment the folder's dotnet commands run with. Only this user may write the folder (mode 0700 on Unix). Its
    // own global.json and Directory.Build.targets, and Directory.Build.props' ImportDirectoryPackagesProps, stop the SDK
    // and MSBuild from reading such files above it.
    private static async Task<Dictionary<string, string>> PrepareRootAsync(string root, string packagesDirectory, string version)
    {
        CopyDirectory(AppsSource, root);
        File.Copy(Path.Combine(Repository.Root, ".editorconfig"), Path.Combine(root, ".editorconfig"));
        File.Copy(Path.Combine(Repository.Root, "global.json"), Path.Combine(root, "global.json"));
        await File.WriteAllTextAsync(Path.Combine(root, "Directory.Build.targets"), "<Project />\n", AcceptanceRun.Ct);
        await File.WriteAllTextAsync(Path.Combine(root, "nuget.config"), NuGetConfig(packagesDirectory), AcceptanceRun.Ct);
        await File.WriteAllTextAsync(
            Path.Combine(root, "Versions.props"),
            VersionsProps(version, PackageVersion("Microsoft.Extensions.Hosting"), PackageVersion("xunit.v3")),
            AcceptanceRun.Ct);
        return new Dictionary<string, string>
        {
            ["NUGET_PACKAGES"] = Path.Combine(root, "packages"),
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
        };
    }

    // This tree's worker app, built against the previous build's packages: so its sources must use only what both offer.
    private async Task<(PreviousPackages, BuiltApp)> BuildPreviousWorkerAsync()
    {
        var root = Directory.CreateTempSubdirectory("bellhop-acceptance-previous-").FullName;
        _previousRoot = root;
        var packages = await PreviousPackages.PackAsync(Path.Combine(root, "previous-packages"));
        var environment = await PrepareRootAsync(Path.Combine(root, "apps"), packages.Directory, packages.Version);
        var directory = Path.Combine(root, "apps", Worker);
        var project = Path.Combine(directory, "AcceptanceWorker.csproj");
        await CommandLine.RunAsync(
            CommandLine.DotNet,
            ["build", project, "-c", "Release", "--disable-build-servers", "-nologo"],
            directory,
            environment,
            TimeSpan.FromMinutes(10));
        return (packages, new BuiltApp("PreviousWorker", directory, project, Path.Combine(directory, "bin", "Release", "net10.0", "AcceptanceWorker.dll"), environment));
    }

    private async Task<BuiltApp> BuildUpgradeAsync()
    {
        await PrepareAsync();
        return await BuildAppAsync(Upgrade, Path.Combine(_root!, Upgrade), "AcceptanceUpgrade.csproj", _environment);
    }

    private async Task<BuiltApp> BuildScenariosAsync()
    {
        await PrepareAsync();
        return await BuildAppAsync(Scenarios, Path.Combine(_root!, Scenarios), "AcceptanceScenarios.csproj", _environment);
    }

    // The same sources as BuildUpgradeAsync's, so they must use only what both package sets offer.
    private async Task<(PreviousPackages, BuiltApp)> BuildBaselineUpgradeAsync()
    {
        var packages = await GetBaselinePackagesAsync();
        var root = Path.GetDirectoryName(packages.Directory)!;
        var environment = await PrepareRootAsync(Path.Combine(root, "apps"), packages.Directory, packages.Version);
        var app = await BuildAppAsync("BaselineUpgrade", Path.Combine(root, "apps", Upgrade), "AcceptanceUpgrade.csproj", environment);
        return (packages, app);
    }

    private async Task<PreviousPackages> PackBaselineAsync()
    {
        var root = Directory.CreateTempSubdirectory("bellhop-acceptance-baseline-").FullName;
        _baselineRoot = root;
        return await PreviousPackages.PackAsync(
            ReleaseBaseline.Current.Reference, BaselineSuffix, Path.Combine(root, "baseline-packages"), ReleaseBaseline.Property);
    }

    private static async Task<BuiltApp> BuildAppAsync(string name, string directory, string project, IReadOnlyDictionary<string, string> environment)
    {
        var projectPath = Path.Combine(directory, project);
        await CommandLine.RunAsync(
            CommandLine.DotNet,
            ["build", projectPath, "-c", "Release", "--disable-build-servers", "-nologo"],
            directory,
            environment,
            TimeSpan.FromMinutes(10));
        return new BuiltApp(name, directory, projectPath, Path.Combine(directory, "bin", "Release", "net10.0", Path.ChangeExtension(project, ".dll")), environment);
    }

    private async Task<BuiltApp> BuildFromPageAsync()
    {
        await PrepareAsync();
        var page = Page();
        var start = Path.Combine(_root!, FromPage);
        Directory.CreateDirectory(start);
        // A reader's machine has none of the acceptance apps' build rules, so these keep the run folder's from applying.
        await File.WriteAllTextAsync(Path.Combine(start, "Directory.Build.props"), _readersBuildProps, AcceptanceRun.Ct);
        await File.WriteAllTextAsync(Path.Combine(start, "Directory.Build.targets"), "<Project />\n", AcceptanceRun.Ct);
        await File.WriteAllTextAsync(Path.Combine(start, ".editorconfig"), "root = true\n", AcceptanceRun.Ct);
        // User secrets are kept under APPDATA wherever it is set, so the page's secret stays in the run's folder.
        var environment = new Dictionary<string, string>(_environment) { ["APPDATA"] = Path.Combine(start, "appdata") };

        var directory = start;
        foreach (var command in page.Setup)
        {
            if (command is ["cd", var to])
            {
                directory = Path.GetFullPath(Path.Combine(directory, to));
                directory.Should().StartWith(start, "the page's project stays where the reader's build rules apply");
                continue;
            }

            await CommandLine.RunAsync(CommandLine.DotNet, command.Skip(1), directory, environment, TimeSpan.FromMinutes(5));
        }

        foreach (var file in page.Files)
        {
            var target = Path.Combine(directory, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, file.Text + "\n", AcceptanceRun.Ct);
        }

        // As the reader builds it: Debug, with the template's settings.
        var project = Directory.GetFiles(directory, "*.csproj").Should().ContainSingle("dotnet new web makes one project").Subject;
        await CommandLine.RunAsync(CommandLine.DotNet, ["build", project, "--disable-build-servers", "-nologo"], directory, environment, TimeSpan.FromMinutes(10));
        var assembly = Path.Combine(directory, "bin", "Debug", "net10.0", Path.ChangeExtension(Path.GetFileName(project), ".dll"));
        return new BuiltApp(FromPage, directory, project, assembly, environment);
    }

    private async Task<BuiltApp> BuildConformanceAsync()
    {
        await PrepareAsync();
        var adapter = Path.Combine(_root!, "PostgresAdapter");
        Directory.CreateDirectory(adapter);
        foreach (var file in PostgresAdapter)
        {
            File.Copy(Path.Combine(Repository.Root, "tests", "integration", "Bellhop.PostgreSql.Integration.Tests", "TestSupport", file), Path.Combine(adapter, file));
        }

        var directory = Path.Combine(_root!, Conformance);
        var project = Path.Combine(directory, "AcceptanceConformance.csproj");
        await CommandLine.RunAsync(
            CommandLine.DotNet,
            ["build", project, "-c", "Release", "--disable-build-servers", "-nologo"],
            directory,
            _environment,
            TimeSpan.FromMinutes(10));
        return new BuiltApp(Conformance, directory, project, Path.Combine(directory, "bin", "Release", "net10.0", "AcceptanceConformance.dll"), _environment);
    }

    // The store's test files keep their folders under the sources folder, and the core's go to Shared/; the repository
    // files the classes read go into the app's folder, beside an empty Bellhop.slnx that marks it as their root.
    private async Task<BuiltApp> BuildStoreSuiteAsync(StoreSuite suite)
    {
        await PrepareAsync();
        var tests = Path.Combine(Repository.Root, "tests");
        var store = Path.Combine(tests, "integration", suite.TestProject);
        var sources = Path.Combine(_root!, suite.Sources);
        var classes = Directory.GetFiles(Path.Combine(store, suite.ClassFolder), suite.ClassPattern);
        classes.Should().NotBeEmpty("{0} derives the suite's classes", suite.TestProject);
        foreach (var file in classes.Concat(suite.Support.Select(f => Path.Combine(store, f))))
        {
            CopyFile(file, Path.Combine(sources, Path.GetRelativePath(store, file)));
        }

        foreach (var file in suite.CoreSupport)
        {
            CopyFile(Path.Combine(tests, "integration", "Bellhop.Integration.Tests", "TestSupport", file), Path.Combine(sources, "Shared", file));
        }

        var directory = Path.Combine(_root!, suite.App);
        if (suite.RepositoryFiles.Count > 0)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Bellhop.slnx"), "<Solution />\n", AcceptanceRun.Ct);
            foreach (var file in suite.RepositoryFiles)
            {
                CopyFile(Path.Combine(Repository.Root, file), Path.Combine(directory, file));
            }
        }

        return await BuildAppAsync(suite.App, directory, suite.Project, _environment);
    }

    private async Task<IReadOnlyDictionary<string, BuiltApp>> BuildAllAsync()
    {
        await PrepareAsync();
        var web = Path.Combine(_root!, Web);
        foreach (var source in Directory.EnumerateFiles(GettingStartedSource, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(GettingStartedSource, source);
            var target = Path.Combine(web, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target);
        }

        var program = await File.ReadAllTextAsync(Path.Combine(web, "Program.cs"), AcceptanceRun.Ct);
        await VariantAsync(web, WebWithoutDashboard, WithoutDashboard(program));
        await VariantAsync(web, WebClientOnly, ClientOnly(program));

        var environment = _environment;
        var apps = new Dictionary<string, BuiltApp>(StringComparer.Ordinal);
        foreach (var (name, project) in new[]
        {
            (Web, "AcceptanceWeb.csproj"),
            (WebWithoutDashboard, "AcceptanceWeb.csproj"),
            (WebClientOnly, "AcceptanceWeb.csproj"),
            (Worker, "AcceptanceWorker.csproj"),
            (Console, "AcceptanceConsole.csproj"),
        })
        {
            var directory = Path.Combine(_root!, name);
            var projectPath = Path.Combine(directory, project);
            await CommandLine.RunAsync(
                CommandLine.DotNet,
                ["build", projectPath, "-c", "Release", "--disable-build-servers", "-nologo"],
                directory,
                environment,
                TimeSpan.FromMinutes(10));
            var assembly = Path.Combine(directory, "bin", "Release", "net10.0", Path.ChangeExtension(project, ".dll"));
            apps[name] = new BuiltApp(name, directory, projectPath, assembly, environment);
        }

        return apps;
    }

    private static async Task VariantAsync(string web, string name, string program)
    {
        var directory = Path.Combine(Path.GetDirectoryName(web)!, name);
        CopyDirectory(web, directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "Program.cs"), program, AcceptanceRun.Ct);
    }

    private static string ReplaceOnce(string text, Regex pattern, string replacement)
    {
        var matches = pattern.Matches(text);
        if (matches.Count != 1)
        {
            throw new InvalidOperationException(
                $"The getting-started Program.cs must match {pattern} exactly once, since the acceptance variants change that line; it matches {matches.Count} times.");
        }

        return pattern.Replace(text, replacement);
    }

    // The apps target net10.0; a package that follows .NET's major version has one entry per target, in an ItemGroup
    // labelled with it.
    private static string PackageVersion(string id) =>
        XDocument.Load(Path.Combine(Repository.Root, "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .Single(e => (string?)e.Attribute("Include") == id && (string?)e.Parent!.Attribute("Label") is null or "net10.0")
            .Attribute("Version")!.Value;

    private static string VersionsProps(string bellhop, string hosting, string xunit) => $"""
        <Project>
          <PropertyGroup>
            <BellhopVersion>{bellhop}</BellhopVersion>
            <HostingVersion>{hosting}</HostingVersion>
            <XunitVersion>{xunit}</XunitVersion>
          </PropertyGroup>
        </Project>
        """;

    private static string NuGetConfig(string packages) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <packageSources>
            <clear />
            <add key="bellhop-packed" value="{SecurityElement.Escape(packages)}" />
            <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
          </packageSources>
          <packageSourceMapping>
            <packageSource key="bellhop-packed">
              <package pattern="Bellhop" />
              <package pattern="Bellhop.*" />
            </packageSource>
            <packageSource key="nuget.org">
              <package pattern="*" />
            </packageSource>
          </packageSourceMapping>
        </configuration>
        """;

    private static void CopyFile(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target);
    }

    private static void CopyDirectory(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            {
                continue;
            }

            var copy = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
    }

    // The whole line with its line break, whichever line breaks the checkout has.
    [GeneratedRegex("""^[ \t]*app\.MapBellhopDashboard\("/jobs"\)\.RequireAuthorization\("Admins"\);\r?\n""", RegexOptions.Multiline)]
    private static partial Regex DashboardLine();

    [GeneratedRegex(@"bellhop\.AddWorker\(\);[^\r\n]*")]
    private static partial Regex AddWorker();
}

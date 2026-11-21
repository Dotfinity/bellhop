using System.Security;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Bellhop.Acceptance.Tests.TestSupport;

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
/// page's split-process web API, which registers the client instead of the worker.
/// </remarks>
public sealed partial class DemoApps : IAsyncDisposable
{
    public const string Web = "Web";
    public const string WebWithoutDashboard = "WebWithoutDashboard";
    public const string WebClientOnly = "WebClientOnly";
    public const string Worker = "Worker";
    public const string Console = "Console";

    private readonly Lock _lock = new();
    private PackedPackages? _packages;
    private string? _root;
    private Task<IReadOnlyDictionary<string, BuiltApp>>? _apps;

    public static string AppsSource => Path.Combine(Repository.Root, "tests", "Bellhop.Acceptance.Tests", "Apps");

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

    /// <summary>The getting-started Program.cs without its dashboard line.</summary>
    public static string WithoutDashboard(string program) => ReplaceOnce(program, DashboardLine(), "");

    /// <summary>The getting-started Program.cs as the page's split-process web API: the client instead of the worker.</summary>
    public static string ClientOnly(string program) => ReplaceOnce(program, AddWorker(), "bellhop.AddClient();");

    public ValueTask DisposeAsync()
    {
        _packages?.Dispose();
        if (_root is not null && Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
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

        return ValueTask.CompletedTask;
    }

    private async Task<IReadOnlyDictionary<string, BuiltApp>> BuildAllAsync()
    {
        _packages = new PackedPackages();
        Version = _packages.Packages.Values.Single(p => p.Id == "Bellhop").Version;
        // Only this user may write it (mode 0700 on Unix). Its own global.json and Directory.Build.targets, and
        // Directory.Build.props' ImportDirectoryPackagesProps, stop the SDK and MSBuild from reading such files above it.
        _root = Directory.CreateTempSubdirectory("bellhop-acceptance-").FullName;
        CopyDirectory(AppsSource, _root);
        File.Copy(Path.Combine(Repository.Root, ".editorconfig"), Path.Combine(_root, ".editorconfig"));
        File.Copy(Path.Combine(Repository.Root, "global.json"), Path.Combine(_root, "global.json"));
        await File.WriteAllTextAsync(Path.Combine(_root, "Directory.Build.targets"), "<Project />\n", AcceptanceRun.Ct);
        await File.WriteAllTextAsync(Path.Combine(_root, "nuget.config"), NuGetConfig(_packages.Directory), AcceptanceRun.Ct);

        var web = Path.Combine(_root, Web);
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

        var environment = new Dictionary<string, string>
        {
            ["NUGET_PACKAGES"] = Path.Combine(_root, "packages"),
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
        };
        await File.WriteAllTextAsync(Path.Combine(_root, "Versions.props"), VersionsProps(Version, HostingVersion()), AcceptanceRun.Ct);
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
            var directory = Path.Combine(_root, name);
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

    private static string HostingVersion() =>
        XDocument.Load(Path.Combine(Repository.Root, "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .Single(e => (string?)e.Attribute("Include") == "Microsoft.Extensions.Hosting")
            .Attribute("Version")!.Value;

    private static string VersionsProps(string bellhop, string hosting) => $"""
        <Project>
          <PropertyGroup>
            <BellhopVersion>{bellhop}</BellhopVersion>
            <HostingVersion>{hosting}</HostingVersion>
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

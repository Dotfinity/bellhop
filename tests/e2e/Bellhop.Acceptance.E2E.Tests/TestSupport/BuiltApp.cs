using System.Text.Json;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>An acceptance app as built outside the repository against the packed packages.</summary>
/// <param name="Name">The app's directory name, such as Worker.</param>
/// <param name="Directory">The directory the app was built in.</param>
/// <param name="Project">The app's project file.</param>
/// <param name="Assembly">The built app's entry assembly.</param>
/// <param name="Environment">The environment its dotnet commands ran with: its own NuGet package folder.</param>
internal sealed record BuiltApp(string Name, string Directory, string Project, string Assembly, IReadOnlyDictionary<string, string> Environment)
{
    /// <summary>The packages the restore resolved and the framework references, transitive ones included.</summary>
    public RuntimeDependencies Dependencies()
    {
        var assets = File.ReadAllText(Path.Combine(Directory, "obj", "project.assets.json"));
        return DependencyAudit.ReadRuntimeDependencies(assets, DependencyAudit.AuthorsFromPackageFolders(assets));
    }

    /// <summary>The project's PackageReference items, as its file declares them.</summary>
    public async Task<IReadOnlyList<string>> PackageReferencesAsync() => await ItemsAsync("PackageReference");

    /// <summary>The project's FrameworkReference items once evaluated, the SDK's implicit ones included.</summary>
    public async Task<IReadOnlyList<string>> FrameworkReferencesAsync() => await ItemsAsync("FrameworkReference");

    /// <summary>What <c>dotnet list package --include-transitive</c> prints for the app.</summary>
    public Task<string> ListPackagesAsync() =>
        CommandLine.RunAsync(CommandLine.DotNet, ["list", Project, "package", "--include-transitive"], Directory, Environment);

    private async Task<IReadOnlyList<string>> ItemsAsync(string item)
    {
        var json = await CommandLine.RunAsync(CommandLine.DotNet, ["msbuild", Project, $"-getItem:{item}", "-nologo"], Directory, Environment);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("Items", out var items) && items.TryGetProperty(item, out var list)
            ? [.. list.EnumerateArray().Select(e => e.GetProperty("Identity").GetString()!)]
            : [];
    }
}

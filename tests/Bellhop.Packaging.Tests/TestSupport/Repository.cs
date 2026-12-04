namespace Bellhop.Packaging.Tests.TestSupport;

public static class Repository
{
    public static string Root { get; } = FindRoot();

    /// <summary>A project under src/ that ships inside another package (the analyzers) opts out with IsPackable=false.</summary>
    public static IReadOnlyList<string> PackableProjects =>
        Directory.GetFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => !File.ReadAllText(p).Contains("<IsPackable>false</IsPackable>", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToList();

    public static string AssetsFile(string projectPath) =>
        Path.Combine(Root, "artifacts", "obj", Path.GetFileNameWithoutExtension(projectPath), "project.assets.json");

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Bellhop.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Bellhop.slnx above {AppContext.BaseDirectory}; the packaging tests must run from inside the repository.");
    }
}

namespace Bellhop.Docs.Tests.TestSupport;

/// <summary>The repository the tests run in, and the documentation pages in it.</summary>
internal static class Repository
{
    // Not documentation of Bellhop: the stories and specs are the plan and the requirements, research.md surveys other
    // libraries, the dashboard's ui folder holds its front-end sources and their dependencies, and sonar-report.md is
    // eng/sonar.sh's output.
    private static readonly string[] _notPages = ["stories/", "specs/", ".claude/", "artifacts/", "src/Bellhop.Dashboard/ui/", "research.md", "sonar-report.md"];

    private static readonly string[] _buildOutput = ["bin", "obj", "node_modules"];

    public static string Root { get; } = FindRoot();

    /// <summary>
    /// Every documentation page, as a path relative to <see cref="Root"/> with forward slashes: every Markdown file in
    /// the repository but those that are not documentation of Bellhop.
    /// </summary>
    public static IReadOnlyList<string> Pages { get; } =
        [.. Directory.GetFiles(Root, "*.md", SearchOption.AllDirectories)
            .Select(Relative)
            .Where(path => !_notPages.Any(excluded => path.StartsWith(excluded, StringComparison.Ordinal)) && !IsBuildOutput(path))
            .Order(StringComparer.Ordinal)];

    /// <summary>The C# files under <paramref name="directory"/>, relative to the root, build output left out.</summary>
    public static IReadOnlyList<string> CSharpFiles(string directory) =>
        [.. Directory.GetFiles(Path.Combine(Root, directory), "*.cs", SearchOption.AllDirectories)
            .Select(Relative)
            .Where(path => !IsBuildOutput(path))
            .Order(StringComparer.Ordinal)];

    /// <summary>A file's text, or null when there is no such file.</summary>
    public static string? ReadOrNull(string relativePath)
    {
        var path = Path.Combine(Root, relativePath);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public static string Read(string relativePath) => File.ReadAllText(Path.Combine(Root, relativePath));

    private static string Relative(string path) => Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static bool IsBuildOutput(string relativePath) => relativePath.Split('/').Any(part => _buildOutput.Contains(part));

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Bellhop.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Bellhop.slnx above {AppContext.BaseDirectory}; the docs tests must run from inside the repository.");
    }
}

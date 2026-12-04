using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;

namespace Bellhop.Packaging.Tests;

/// <summary>
/// The release the compatibility checks compare this build with: the git ref that <see cref="Property"/> in
/// src/Directory.Build.props names, read from this clone. Every check reads the baseline's files from that commit, so a
/// shallow clone without it fails each check with a message that says so, never passes it.
/// </summary>
/// <param name="Reference">The ref as the setting gives it.</param>
/// <param name="Commit">The commit it resolves to.</param>
/// <param name="Version">The baseline's VersionPrefix.</param>
/// <param name="BuildVersion">This build's VersionPrefix.</param>
public sealed record ReleaseBaseline(string Reference, string Commit, string Version, string BuildVersion)
{
    public const string Property = "BellhopReleaseBaseline";

    public const string PropsPath = "src/Directory.Build.props";

    private static readonly Lazy<ReleaseBaseline> Configured = new(Read);

    /// <summary>The baseline the repository's setting names, resolved once per process.</summary>
    public static ReleaseBaseline Current => Configured.Value;

    /// <summary>The repository's root: the nearest folder above the test's output that holds Bellhop.slnx.</summary>
    public static string RepositoryRoot { get; } = FindRoot();

    /// <summary>
    /// Whether this build is in the baseline's major version. Within it a breaking change fails the checks; a build of a
    /// later major may break, and must carry that major's upgrade guide and breaking-change list instead.
    /// </summary>
    public bool SameMajor => Major(BuildVersion) == Major(Version);

    /// <summary>A file's text at the baseline commit; <paramref name="path"/> is relative to the root, with forward slashes.</summary>
    public string ReadFile(string path) => Git("show", "--end-of-options", $"{Commit}:{path}");

    /// <summary>The paths of the files directly in a folder at the baseline commit, with forward slashes, ordered.</summary>
    public IReadOnlyList<string> ListFiles(string directory) =>
        [.. Git("ls-tree", "--name-only", "--end-of-options", Commit, directory.TrimEnd('/') + "/")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Order(StringComparer.Ordinal)];

    /// <summary>The major version of a SemVer version such as 1.2.3 or 1.2.3-preview.1.</summary>
    public static int Major(string version) =>
        int.Parse(version.Split('.', 2)[0], NumberStyles.None, CultureInfo.InvariantCulture);

    /// <summary>The VersionPrefix and the baseline setting of a src/Directory.Build.props text.</summary>
    public static (string VersionPrefix, string? Baseline) ReadProps(string text)
    {
        var properties = Properties(text);
        var version = properties.SingleOrDefault(e => e.Name.LocalName == "VersionPrefix")?.Value.Trim()
            ?? throw new InvalidDataException($"{PropsPath} sets no VersionPrefix.");
        var baseline = properties.SingleOrDefault(e => e.Name.LocalName == Property)?.Value.Trim();
        return (version, baseline);
    }

    /// <summary>
    /// The VersionSuffix of a src/Directory.Build.props text, such as preview.1, or null for a release build, which sets
    /// none or an empty one.
    /// </summary>
    public static string? ReadVersionSuffix(string text) =>
        Properties(text).SingleOrDefault(e => e.Name.LocalName == "VersionSuffix")?.Value.Trim() is { Length: > 0 } suffix ? suffix : null;

    private static ReleaseBaseline Read()
    {
        var (buildVersion, reference) = ReadProps(File.ReadAllText(Path.Combine(RepositoryRoot, PropsPath)));
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new InvalidDataException($"{PropsPath} sets no {Property}: the compatibility checks need the release to compare with.");
        }

        string commit;
        try
        {
            commit = Git("rev-parse", "--verify", "--end-of-options", $"{reference}^{{commit}}").Trim();
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException(
                $"{Property} names {reference}, which is no commit of this clone. A shallow clone needs the commit fetched: " +
                "CI checks out the full history for it.",
                exception);
        }

        var (version, _) = ReadProps(Git("show", "--end-of-options", $"{commit}:{PropsPath}"));
        return new ReleaseBaseline(reference, commit, version, buildVersion);
    }

    private static List<XElement> Properties(string text) =>
        [.. XDocument.Parse(text).Descendants().Where(e => e.Parent?.Name.LocalName == "PropertyGroup")];

    private static string Git(params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = RepositoryRoot,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start git.");
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed with exit code {process.ExitCode}: {stderr.Result.Trim()}");
        }

        return stdout.ReplaceLineEndings("\n");
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Bellhop.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Bellhop.slnx above {AppContext.BaseDirectory}; the release checks must run from inside the repository.");
    }
}

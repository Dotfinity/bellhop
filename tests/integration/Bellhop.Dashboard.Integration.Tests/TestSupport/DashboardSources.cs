namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>The dashboard's sources in the repository, found from the test assembly by walking up to Bellhop.slnx.</summary>
internal static class DashboardSources
{
    private static readonly Lazy<string> _repositoryRoot = new(() =>
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Bellhop.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Bellhop.slnx above {AppContext.BaseDirectory}; the tests run from the repository's build output.");
    });

    /// <summary>THIRD-PARTY-NOTICES.txt at the repository's root, which the package ships.</summary>
    public static string Notices => Path.Combine(_repositoryRoot.Value, ThirdPartyNotices.FileName);

    /// <summary>src/Bellhop.Dashboard.</summary>
    public static string Project => Path.Combine(_repositoryRoot.Value, "src", "Bellhop.Dashboard");

    /// <summary>src/Bellhop.Dashboard/ui, the front end's sources.</summary>
    public static string Ui => Path.Combine(Project, "ui");

    /// <summary>src/Bellhop.Dashboard/ui/dist, the built front end the package embeds.</summary>
    public static string Dist => Path.Combine(Ui, "dist");
}

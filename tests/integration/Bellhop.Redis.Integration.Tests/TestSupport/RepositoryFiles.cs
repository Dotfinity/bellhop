namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>Files of the repository the tests read as they are checked in: the key-layout document and the scripts' sources.</summary>
internal static class RepositoryFiles
{
    public static string Root { get; } = FindRoot();

    public static string KeyLayoutDocument => Path.Combine(Root, "docs", "redis-key-layout.md");

    public static string ScriptsDirectory => Path.Combine(Root, "src", "Bellhop.Redis", "Scripts");

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Bellhop.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Bellhop.slnx above {AppContext.BaseDirectory}; the Redis tests read the repository's files.");
    }
}

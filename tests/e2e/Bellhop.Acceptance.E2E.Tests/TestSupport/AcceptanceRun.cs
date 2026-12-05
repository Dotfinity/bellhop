namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// The acceptance run packs src/ (or reads BELLHOP_PACKAGES_DIR), builds the acceptance apps against those packages
/// outside the repository and runs them as processes on PostgreSQL in Docker. That takes minutes, so it is opt-in.
/// </summary>
internal static class AcceptanceRun
{
    public const string Variable = "BELLHOP_ACCEPTANCE";

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Skips the calling test unless <see cref="Variable"/> is 1.</summary>
    public static void RequireEnabled()
    {
        if (Environment.GetEnvironmentVariable(Variable) != "1")
        {
            Assert.Skip(
                $"The acceptance run builds the apps against the packed packages and runs them on PostgreSQL in Docker, which takes minutes. " +
                $"Run it with {Variable}=1 dotnet test --project tests/e2e/Bellhop.Acceptance.E2E.Tests.");
        }
    }

    /// <summary>A directory of its own for one test's records, under artifacts/acceptance/, emptied first.</summary>
    public static string RecordsDirectory(string test)
    {
        var directory = Path.Combine(Repository.Root, "artifacts", "acceptance", test);
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }

        Directory.CreateDirectory(directory);
        return directory;
    }
}

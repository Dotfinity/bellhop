using System.Diagnostics;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// The packages of the build before the one under test, packed from the commit that <see cref="Variable"/> names, by
/// default <c>HEAD~1</c>: before a release is published there is no earlier package to install, so the adjacent build
/// stands in for it. They carry the version suffix <see cref="Suffix"/>, so no restore can take them for the packages
/// under test, or those for them.
/// </summary>
/// <param name="Reference">The git reference packed, as given.</param>
/// <param name="Commit">The commit it resolved to.</param>
/// <param name="SameTreeAsHead">Whether that commit's files are HEAD's, so both builds come from one source.</param>
/// <param name="Version">The version of every package packed.</param>
/// <param name="Directory">The folder holding the .nupkg files.</param>
/// <param name="PackTime">How long checking the commit out and packing it took.</param>
internal sealed record PreviousPackages(string Reference, string Commit, bool SameTreeAsHead, string Version, string Directory, TimeSpan PackTime)
{
    public const string Variable = "BELLHOP_PREVIOUS_REF";

    public const string DefaultReference = "HEAD~1";

    public const string Suffix = "previous.1";

    /// <summary>
    /// Checks the commit out into a temporary git worktree of its own, packs every package of its solution into
    /// <paramref name="output"/>, and removes the worktree, also when the pack fails.
    /// </summary>
    public static Task<PreviousPackages> PackAsync(string output)
    {
        // A push that creates a branch has no commit before it, which GitHub gives as forty zeros.
        var reference = Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } configured && configured.Trim('0').Length > 0
            ? configured
            : DefaultReference;
        return PackAsync(reference, Suffix, output, Variable);
    }

    /// <summary>
    /// Checks <paramref name="reference"/> out into a temporary git worktree of its own, lets <paramref name="edit"/>
    /// change its files, packs <paramref name="project"/> (by default the whole solution) into <paramref name="output"/>
    /// with the version suffix <paramref name="suffix"/>, and removes the worktree, also when the pack fails.
    /// </summary>
    /// <param name="setting">What names the reference, for the message when it is no commit of this clone.</param>
    public static async Task<PreviousPackages> PackAsync(
        string reference, string suffix, string output, string setting, Func<string, Task>? edit = null, string project = "Bellhop.slnx")
    {
        var started = Stopwatch.StartNew();
        string commit;
        try
        {
            commit = (await GitAsync("rev-parse", "--verify", "--end-of-options", $"{reference}^{{commit}}")).Trim();
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException(
                $"{setting} names {reference}, which is no commit of this clone. A shallow clone needs the commit fetched: " +
                "CI checks out the full history for it.",
                exception);
        }

        var sameTree = (await GitAsync("rev-parse", $"{commit}^{{tree}}")).Trim() == (await GitAsync("rev-parse", "HEAD^{tree}")).Trim();

        await InWorktreeAsync(commit, async source =>
        {
            if (edit is not null)
            {
                await edit(source);
            }

            await CommandLine.RunAsync(
                CommandLine.DotNet,
                ["pack", project, "-c", "Release", "-o", output, $"-p:VersionSuffix={suffix}", "--disable-build-servers", "-nologo"],
                source,
                timeout: TimeSpan.FromMinutes(20));
        });

        var packages = System.IO.Directory.GetFiles(output, "*.nupkg").Select(PackageInfo.Read).ToList();
        var bellhop = packages.SingleOrDefault(p => p.Id == "Bellhop")
            ?? throw new InvalidOperationException($"Packing {reference} ({commit}) made no Bellhop package.");
        var versions = packages.Select(p => p.Version).Distinct().ToList();
        if (versions.Count != 1 || !bellhop.Version.EndsWith("-" + suffix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Packing {reference} ({commit}) made versions {string.Join(", ", versions)}, not one version ending in -{suffix}.");
        }

        return new PreviousPackages(reference, commit, sameTree, bellhop.Version, output, started.Elapsed);
    }

    /// <summary>
    /// Checks <paramref name="commit"/> out into a temporary git worktree of its own, outside the repository and the
    /// acceptance apps' folder so no build file or NuGet config above it applies, runs <paramref name="work"/> in it, and
    /// removes the worktree, also when the work fails.
    /// </summary>
    public static async Task InWorktreeAsync(string commit, Func<string, Task> work)
    {
        var source = Path.Combine(Path.GetTempPath(), "bellhop-previous-" + Guid.NewGuid().ToString("N"));

        // A run stopped before its cleanup leaves its worktree registered; forget every one whose folder is gone.
        await GitAsync("worktree", "prune");
        await GitAsync("worktree", "add", "--detach", source, commit);
        try
        {
            await work(source);
        }
        finally
        {
            await RemoveWorktreeAsync(source);
        }
    }

    // Teardown: the test's token may be cancelled by now, and a worktree left behind stays registered in the clone. It
    // runs in the pack's finally, so it never throws: its failure would hide the pack's.
    private static async Task RemoveWorktreeAsync(string source)
    {
        try
        {
            await CommandLine.RunAsync("git", ["worktree", "remove", "--force", source], Repository.Root, timeout: TimeSpan.FromMinutes(2), ct: CancellationToken.None);
        }
        catch (Exception removal) when (removal is InvalidOperationException or TimeoutException)
        {
            // A file still held open keeps git from deleting the folder: delete what it can, and forget the worktree.
            try
            {
                System.IO.Directory.Delete(source, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // In the temp folder; the prune below still unregisters it.
            }

            try
            {
                await CommandLine.RunAsync("git", ["worktree", "prune"], Repository.Root, timeout: TimeSpan.FromMinutes(2), ct: CancellationToken.None);
            }
            catch (Exception prune) when (prune is InvalidOperationException or TimeoutException)
            {
                // The next pack prunes before it adds its worktree.
            }
        }
    }

    private static Task<string> GitAsync(params string[] arguments) =>
        CommandLine.RunAsync("git", arguments, Repository.Root, timeout: TimeSpan.FromMinutes(5));
}

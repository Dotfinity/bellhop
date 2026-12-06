using System.Diagnostics;
using System.Security;
using Bellhop.Packaging.Tests.TestSupport;

namespace Bellhop.Packaging.Tests.Packages;

/// <summary>
/// An application outside the repository, with no Directory.Build or package files above it read, that installs the
/// packed packages as a user would: the packed folder is the only source of Bellhop packages, nuget.org of the rest, and
/// the application restores into a package folder of its own, so no Bellhop package cached by an earlier pack of the same
/// version is used.
/// </summary>
internal static class ConsumerApplication
{
    public const string ProjectFile = "Application.csproj";

    public const string DefaultFramework = "net10.0";

    /// <summary>
    /// Writes the project for <paramref name="framework"/>, referencing <paramref name="packages"/>, and each source file by
    /// its relative path: a class library, or with <paramref name="executable"/> a console application that
    /// <see cref="RunAsync"/> runs.
    /// </summary>
    public static void Write(
        string root,
        string packedDirectory,
        IReadOnlyList<(string Id, string Version)> packages,
        IReadOnlyDictionary<string, string> sources,
        bool executable = false,
        string framework = DefaultFramework)
    {
        File.Copy(Path.Combine(Repository.Root, "global.json"), Path.Combine(root, "global.json"));
        File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = true\n");
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<Project />\n");
        File.WriteAllText(Path.Combine(root, "Directory.Build.targets"), "<Project />\n");
        File.WriteAllText(Path.Combine(root, "nuget.config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="bellhop-packed" value="{SecurityElement.Escape(packedDirectory)}" />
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
            """);
        var references = string.Concat(packages.Select(p => $"""

                <PackageReference Include="{p.Id}" Version="{p.Version}" />
            """));
        var outputType = executable
            ? """

                <OutputType>Exe</OutputType>
            """
            : string.Empty;
        File.WriteAllText(Path.Combine(root, ProjectFile), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>{outputType}
                <TargetFramework>{framework}</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps>
              </PropertyGroup>
              <ItemGroup>{references}
              </ItemGroup>
            </Project>
            """);
        foreach (var (path, text) in sources)
        {
            File.WriteAllText(Path.Combine(root, path), text);
        }
    }

    /// <summary>
    /// Restores and builds the application; a build still running after 10 minutes, far past a restore from a slow feed, is
    /// killed and reported.
    /// </summary>
    public static Task<(int ExitCode, string Output)> BuildAsync(string root) =>
        DotnetAsync(root, TimeSpan.FromMinutes(10), "build", Path.Combine(root, ProjectFile), "-c", "Release", "--disable-build-servers", "-nologo");

    /// <summary>Runs the built application; one still running after <paramref name="timeout"/> is killed and reported.</summary>
    public static Task<(int ExitCode, string Output)> RunAsync(string root, TimeSpan timeout, string framework = DefaultFramework) =>
        DotnetAsync(root, timeout, Path.Combine(root, "bin", "Release", framework, "Application.dll"));

    /// <summary>The restore graph of the built application.</summary>
    public static string AssetsFile(string root) => Path.Combine(root, "obj", "project.assets.json");

    /// <summary>
    /// Deletes the application's folder, as a test's cleanup: a folder that cannot be deleted, such as one a killed process
    /// still held, is left in the temp folder and reported as a diagnostic, so the cleanup never hides the test's outcome.
    /// </summary>
    public static void Delete(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TestContext.Current.SendDiagnosticMessage($"Could not delete {root}: {exception.Message}");
        }
    }

    private static async Task<(int ExitCode, string Output)> DotnetAsync(string root, TimeSpan timeout, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = root,
            Environment =
            {
                ["NUGET_PACKAGES"] = Path.Combine(root, "packages"),
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                ["DOTNET_NOLOGO"] = "1",
            },
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start dotnet {arguments[0]}.");
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            // On a timeout and on the test's cancellation alike, so no build or application outlives the test.
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited meanwhile.
            }

            await process.WaitForExitAsync(CancellationToken.None);
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            return (-1, $"dotnet {string.Join(' ', arguments)} was still running after {timeout} and was killed.{Environment.NewLine}{await stdout}{await stderr}");
        }

        return (process.ExitCode, await stdout + await stderr);
    }
}

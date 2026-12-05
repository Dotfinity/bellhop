using System.Diagnostics;
using Bellhop.Packaging.Tests.Packages;

namespace Bellhop.Packaging.Tests.TestSupport;

/// <summary>Uses BELLHOP_PACKAGES_DIR when set (CI, eng/gate.sh); otherwise packs src/ itself rather than skipping.</summary>
public sealed class PackedPackages : IDisposable
{
    private readonly string? _temporaryDirectory;

    public PackedPackages()
    {
        var configured = Environment.GetEnvironmentVariable("BELLHOP_PACKAGES_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            Directory = Path.GetFullPath(configured);
        }
        else
        {
            _temporaryDirectory = Path.Combine(Path.GetTempPath(), "bellhop-packages-" + Guid.NewGuid().ToString("N"));
            Directory = _temporaryDirectory;
            foreach (var project in Repository.PackableProjects)
            {
                Pack(project, Directory);
            }
        }

        Packages = System.IO.Directory.GetFiles(Directory, "*.nupkg")
            .Order(StringComparer.Ordinal)
            .ToDictionary(path => path, PackageInfo.Read);

        if (Packages.Count == 0)
        {
            throw new InvalidOperationException($"No .nupkg files in {Directory}.");
        }
    }

    public string Directory { get; }

    /// <summary>Keyed by .nupkg path.</summary>
    public IReadOnlyDictionary<string, PackageInfo> Packages { get; }

    public void Dispose()
    {
        if (_temporaryDirectory is not null && System.IO.Directory.Exists(_temporaryDirectory))
        {
            System.IO.Directory.Delete(_temporaryDirectory, recursive: true);
        }
    }

    private static void Pack(string project, string output)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "pack", project, "-c", "Release", "-o", output, "--nologo" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Repository.Root,
        };

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet pack.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"dotnet pack {project} failed with exit code {process.ExitCode}:\n{stdout.Result}\n{stderr.Result}");
        }
    }
}

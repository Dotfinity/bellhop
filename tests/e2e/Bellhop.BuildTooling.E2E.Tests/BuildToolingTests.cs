using System.Diagnostics;
using System.Reflection;

namespace Bellhop.BuildTooling.Tests;

/// <summary>
/// Runs the real build-time tools against a sample application that registers Bellhop with a worker and records
/// the store's creation and Bellhop's log events, and reads back what each run recorded.
/// </summary>
public sealed class BuildToolingTests : IDisposable
{
    private static readonly TimeSpan _toolTimeout = TimeSpan.FromMinutes(3);

    private readonly string _sample = typeof(BuildToolingTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "SampleAssembly").Value!;

    private readonly string _work = Directory.CreateTempSubdirectory("bellhop-tooling-").FullName;

    private string SampleFolder => Path.GetDirectoryName(_sample)!;

    private string RecordFile => Path.Combine(_work, "record.txt");

    [Fact]
    [Trait("Req", "REQ-57")]
    [Trait("Req", "REQ-14")]
    public async Task OpenApiDocumentGeneration_StartsTheHost_ButBellhopStartsNoWorkerAndTouchesNoStore()
    {
        var output = Path.Combine(_work, "documents");
        var run = await RunAsync(
            "dotnet",
            [
                Path.Combine(SampleFolder, "build-tools", "getdocument", "dotnet-getdocument.dll"),
                "--assembly", _sample,
                "--file-list", Path.Combine(_work, "documents.txt"),
                "--framework", ".NETCoreApp,Version=v10.0",
                "--output", output,
                "--project", "Bellhop.BuildTooling.Sample",
            ]);

        run.ExitCode.Should().Be(0, run.Output);
        Directory.GetFiles(output, "*.json").Should().NotBeEmpty("the tool wrote the document, so it read the app's services");

        // The assumption fails for this tool: it starts the host, with a server that does nothing, so the node is
        // asked to start. Bellhop recognises the tool and starts neither the node nor the worker.
        Recorded().Should().Equal(["bellhop configured", "log BuildToolingDetected"], run.Output);
    }

    [Fact]
    [Trait("Req", "REQ-57")]
    [Trait("Req", "REQ-14")]
    public async Task EfCoreDesignTimeServices_BuildTheHostWithoutStartingIt()
    {
        var run = await RunAsync(
            "dotnet",
            [
                "exec",
                "--depsfile", Path.ChangeExtension(_sample, ".deps.json"),
                "--runtimeconfig", Path.ChangeExtension(_sample, ".runtimeconfig.json"),
                Path.Combine(SampleFolder, "build-tools", "ef", "ef.dll"),
                "dbcontext", "info",
                "--assembly", _sample,
                "--startup-assembly", _sample,
                "--project-dir", SampleFolder,
                "--root-namespace", "Bellhop.BuildTooling.Sample",
                "--language", "C#",
                "--framework", "net10.0",
                "--working-dir", _work,
            ]);

        run.ExitCode.Should().Be(0, run.Output);
        run.Output.Should().Contain("SampleDbContext", "the tool built the host and created the context from its services");
        Recorded().Should().Equal(["bellhop configured"], run.Output);
    }

    [Fact]
    [Trait("Req", "REQ-14")]
    public async Task SampleRunAsAnApplication_StartsTheWorkerAndCreatesTheStore()
    {
        var run = await RunAsync("dotnet", [_sample, "--urls", "http://127.0.0.1:0"], ("BELLHOP_SAMPLE_STOP_WHEN_STARTED", "1"));

        run.ExitCode.Should().Be(0, run.Output);
        Recorded().Should().ContainInOrder(["bellhop configured", "store created", "log WorkerStarted"], "the recording sees a real start");
    }

    public void Dispose() => Directory.Delete(_work, recursive: true);

    private IReadOnlyList<string> Recorded() => File.Exists(RecordFile) ? File.ReadAllLines(RecordFile) : [];

    private async Task<(int ExitCode, string Output)> RunAsync(string fileName, IEnumerable<string> arguments, params (string Name, string Value)[] environment)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _work,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["BELLHOP_SAMPLE_RECORD"] = RecordFile;
        start.Environment["DOTNET_ENVIRONMENT"] = "Development";
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(_toolTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException exception)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} {string.Join(' ', start.ArgumentList)} did not finish within {_toolTimeout}.", exception);
        }

        return (process.ExitCode, $"{await stdout}{Environment.NewLine}{await stderr}");
    }
}

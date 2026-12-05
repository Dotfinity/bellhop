using System.ComponentModel;
using System.Diagnostics;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>Runs a command to completion, such as <c>dotnet build</c> or <c>docker run</c>, and returns what it wrote.</summary>
internal static class CommandLine
{
    public static string DotNet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";

    /// <summary>Runs the command and throws, with its output, when it exits with anything but 0.</summary>
    /// <param name="ct">The test's token by default; teardown passes <see cref="CancellationToken.None"/> so a cancelled test still cleans up.</param>
    public static async Task<string> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        TimeSpan? timeout = null,
        CancellationToken? ct = null)
    {
        var (exitCode, output, error, command) = await RunUncheckedAsync(fileName, arguments, workingDirectory, environment, timeout, ct);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"{command} exited with {exitCode}:\n{output}\n{error}");
        }

        return output;
    }

    /// <summary>
    /// Runs the command and returns its exit code and what it wrote, whatever the code: for a command whose failure is
    /// the outcome a test expects. It throws only when the command cannot start or does not finish in time.
    /// </summary>
    public static async Task<(int ExitCode, string Output, string Error, string Command)> RunUncheckedAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        TimeSpan? timeout = null,
        CancellationToken? ct = null)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        var command = $"{fileName} {string.Join(' ', start.ArgumentList)}";
        var cancel = ct ?? AcceptanceRun.Ct;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout ?? TimeSpan.FromMinutes(5));
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {fileName}.");
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException(
                $"The acceptance run could not start {fileName}: it needs the .NET SDK and a running Docker on this machine. {exception.Message}",
                exception);
        }

        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException exception)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                if (cancel.IsCancellationRequested)
                {
                    throw;
                }

                throw new TimeoutException($"{command} did not finish in time:\n{await output}\n{await error}", exception);
            }

            return (process.ExitCode, await output, await error, command);
        }
    }
}

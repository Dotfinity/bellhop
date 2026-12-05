using System.Diagnostics;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>The docker CLI, as the suite's servers and Lua compilers run it. Every container it starts is labelled <see cref="Label"/>.</summary>
internal static class Docker
{
    /// <summary>The label of every container the suite starts, so a leftover one is easy to find and remove.</summary>
    public const string Label = "bellhop-tests=redis";

    /// <summary>Runs docker with the arguments and returns its standard output, writing <paramref name="input"/> to its standard input.</summary>
    /// <exception cref="InvalidOperationException">docker exited with a code other than 0.</exception>
    public static async Task<string> RunAsync(IReadOnlyList<string> arguments, string? input, CancellationToken ct)
    {
        var result = await TryRunAsync(arguments, input, ct);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {arguments[0]} exited with {result.ExitCode}: {result.Error.Trim()}");
        }

        return result.Output;
    }

    /// <summary>Runs docker and returns its exit code and both outputs, whatever the exit code.</summary>
    public static async Task<(int ExitCode, string Output, string Error)> TryRunAsync(IReadOnlyList<string> arguments, string? input, CancellationToken ct)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;

        // A cancelled run leaves no docker process behind.
        using var kill = ct.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It had already exited.
            }
        });
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        if (input is not null)
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), ct);
            process.StandardInput.Close();
        }

        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output, await error);
    }

    /// <summary>Removes the container and its volumes; a container already gone is no failure.</summary>
    public static Task RemoveAsync(string container) => TryRunAsync(["rm", "--force", "--volumes", container], null, CancellationToken.None);
}

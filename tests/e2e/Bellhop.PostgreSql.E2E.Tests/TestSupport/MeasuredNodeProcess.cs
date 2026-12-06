using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading.Channels;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The worker node of tests/support/Bellhop.MeasuredNode, in a process of its own, so a measurement of its CPU or memory counts
/// that one node and nothing of the test process. It talks over one line of stdin and stdout per command, each answer
/// starting with its command; everything it writes is captured, and a clean stop fails the test if that output holds
/// the suite's canary password.
/// </summary>
/// <remarks>Not thread-safe: one command at a time.</remarks>
internal sealed class MeasuredNodeProcess : IAsyncDisposable
{
    public const string ConnectionVariable = "BELLHOP_MEASURED_NODE_CONNECTION";

    /// <summary>The owner's reference machine has 2 vCPUs, so the runtime sizes its thread pool and GC as it would there.</summary>
    public const int ReferenceProcessorCount = 2;

    private const string _processorCountVariable = "DOTNET_PROCESSOR_COUNT";

    // Configuration the test process inherited would otherwise reach the node's host, or change its runtime.
    private static readonly string[] _inheritedPrefixes = ["Bellhop__", "Logging__", "DOTNET_", "ASPNETCORE_"];

    private static readonly TimeSpan _startTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _answerTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _stopTimeout = TimeSpan.FromSeconds(60);

    private readonly Process _process;
    private readonly Channel<string> _lines = System.Threading.Channels.Channel.CreateUnbounded<string>();
    private readonly ConcurrentQueue<string> _output = new();

    private MeasuredNodeProcess(Process process)
    {
        _process = process;
    }

    /// <summary>The path of Bellhop.MeasuredNode.dll, which the build passes in as assembly metadata.</summary>
    public static string AssemblyPath { get; } = typeof(MeasuredNodeProcess).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "MeasuredNodeAssembly").Value!;

    /// <summary>Everything the process wrote to stdout and stderr so far, one line each.</summary>
    public IReadOnlyList<string> Output => [.. _output];

    /// <summary>The CPU time the process has used, user and kernel, as the operating system counts it now.</summary>
    public TimeSpan TotalProcessorTime
    {
        get
        {
            _process.Refresh();
            return _process.TotalProcessorTime;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Starts the node on the database <paramref name="connectionString"/> names and waits until it is ready.</summary>
    /// <param name="arguments">Options on the command line, such as <c>--Bellhop:Worker:Concurrency=10</c>.</param>
    public static async Task<MeasuredNodeProcess> StartAsync(string connectionString, params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(AssemblyPath),
        };
        start.ArgumentList.Add(AssemblyPath);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var inherited in start.Environment.Keys.Where(k => _inheritedPrefixes.Any(p => k.StartsWith(p, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            start.Environment.Remove(inherited);
        }

        start.Environment[ConnectionVariable] = connectionString;
        start.Environment[_processorCountVariable] = ReferenceProcessorCount.ToString(CultureInfo.InvariantCulture);

        var process = new Process { StartInfo = start };
        var node = new MeasuredNodeProcess(process);
        process.OutputDataReceived += (_, e) => node.Received(e.Data, stdout: true);
        process.ErrorDataReceived += (_, e) => node.Received(e.Data, stdout: false);
        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            throw;
        }

        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await node.AnswerAsync("ready", _startTimeout);
        }
        catch
        {
            await node.DisposeAsync();
            throw;
        }

        return node;
    }

    /// <summary>How many held jobs' handlers are running in the node now.</summary>
    public async Task<int> RunningAsync() => int.Parse(await AskAsync("running"), CultureInfo.InvariantCulture);

    /// <summary>The node's GC heap after full blocking compacting collections, and its working set, in bytes.</summary>
    public async Task<(long Heap, long WorkingSet)> HeapAsync()
    {
        var parts = (await AskAsync("heap")).Split(' ');
        return (long.Parse(parts[0], CultureInfo.InvariantCulture), long.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Stops the node's host and waits for the process to exit, killing it if it does not in time, then fails the test if
    /// anything the process wrote holds the canary password.
    /// </summary>
    /// <returns>The process's exit code; -1 when it had to be killed.</returns>
    public async Task<int> StopAsync()
    {
        if (!_process.HasExited)
        {
            await _process.StandardInput.WriteLineAsync("stop");
            await _process.StandardInput.FlushAsync(Ct);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(_stopTimeout);
        int exitCode;
        try
        {
            await _process.WaitForExitAsync(timeout.Token);
            exitCode = _process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(CancellationToken.None);
            if (Ct.IsCancellationRequested)
            {
                throw;
            }

            exitCode = -1;
        }

        // The output is complete once the process has exited and its readers have drained it.
        _process.WaitForExit();
        AssertNoSecretsLeaked();
        return exitCode;
    }

    /// <summary>Fails the test if anything the process wrote so far holds the suite's canary password.</summary>
    public void AssertNoSecretsLeaked() =>
        _output.Should().NotContain(
            line => line.Contains(SecretScan.CanaryPassword, StringComparison.Ordinal),
            "the measured node must never write its connection string's password");

    /// <summary>Kills the process if it is still running; it never fails, so it cannot hide a failure already thrown.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync(CancellationToken.None);
            }
        }
        catch (InvalidOperationException)
        {
            // Not started, or already gone.
        }
        finally
        {
            _process.Dispose();
        }
    }

    private void Received(string? line, bool stdout)
    {
        if (line is null)
        {
            if (stdout)
            {
                _lines.Writer.TryComplete();
            }

            return;
        }

        _output.Enqueue(stdout ? line : "stderr: " + line);
        if (stdout)
        {
            _lines.Writer.TryWrite(line);
        }
    }

    private async Task<string> AskAsync(string command)
    {
        await _process.StandardInput.WriteLineAsync(command);
        await _process.StandardInput.FlushAsync(Ct);
        return await AnswerAsync(command, _answerTimeout);
    }

    /// <summary>The value of the next line that answers <paramref name="command"/>; any other line, such as a late answer, is skipped.</summary>
    private async Task<string> AnswerAsync(string command, TimeSpan timeout)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var line = await _lines.Reader.ReadAsync(limit.Token);
                if (line == command)
                {
                    return "";
                }

                if (line.StartsWith(command + " ", StringComparison.Ordinal))
                {
                    return line[(command.Length + 1)..];
                }
            }
        }
        catch (OperationCanceledException exception) when (!Ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The measured node did not answer {command} within {timeout}. It wrote:\n{Describe()}", exception);
        }
        catch (ChannelClosedException exception)
        {
            throw new InvalidOperationException($"The measured node exited before it answered {command}. It wrote:\n{Describe()}", exception);
        }
    }

    private string Describe() => _output.IsEmpty ? "(nothing)" : string.Join('\n', _output);
}

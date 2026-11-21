using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading.Channels;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The worker node of tests/Bellhop.MeasuredNode, in a process of its own, so a measurement of its CPU or memory counts
/// that one node and nothing of the test process. It talks over one line of stdin and stdout per command; everything
/// it writes is captured, and disposing it fails the test if that output holds the suite's canary password.
/// </summary>
/// <remarks>Not thread-safe: one command at a time.</remarks>
internal sealed class MeasuredNodeProcess : IAsyncDisposable
{
    public const string ConnectionVariable = "BELLHOP_MEASURED_NODE_CONNECTION";

    /// <summary>The owner's reference machine has 2 vCPUs, so the runtime sizes its thread pool and GC as it would there.</summary>
    public const int ReferenceProcessorCount = 2;

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(60);

    private readonly Process _process;
    private readonly Channel<string> _answers = System.Threading.Channels.Channel.CreateUnbounded<string>();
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

        start.Environment[ConnectionVariable] = connectionString;
        start.Environment["DOTNET_PROCESSOR_COUNT"] = ReferenceProcessorCount.ToString(CultureInfo.InvariantCulture);

        var node = new MeasuredNodeProcess(new Process { StartInfo = start });
        node._process.OutputDataReceived += (_, e) => node.Received(e.Data, answer: true);
        node._process.ErrorDataReceived += (_, e) => node.Received(e.Data, answer: false);
        node._process.Start();
        node._process.BeginOutputReadLine();
        node._process.BeginErrorReadLine();
        try
        {
            var ready = await node.NextAnswerAsync(StartTimeout, "start");
            ready.Should().Be("ready", "the node prints ready once its host has started; it wrote:\n{0}", node.Describe());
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

    /// <summary>Stops the node's host and waits for the process to exit, killing it if it does not in time.</summary>
    /// <returns>The process's exit code; -1 when it had to be killed.</returns>
    public async Task<int> StopAsync()
    {
        if (!_process.HasExited)
        {
            await _process.StandardInput.WriteLineAsync("stop");
            await _process.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(StopTimeout);
        try
        {
            await _process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(CancellationToken.None);
            return -1;
        }

        return _process.ExitCode;
    }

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
        finally
        {
            _process.Dispose();
        }

        _output.Should().NotContain(
            line => line.Contains(SecretScan.CanaryPassword, StringComparison.Ordinal),
            "the measured node must never write its connection string's password");
    }

    private void Received(string? line, bool answer)
    {
        if (line is null)
        {
            if (answer)
            {
                _answers.Writer.TryComplete();
            }

            return;
        }

        _output.Enqueue(answer ? line : "stderr: " + line);
        if (answer)
        {
            _answers.Writer.TryWrite(line);
        }
    }

    private async Task<string> AskAsync(string command)
    {
        await _process.StandardInput.WriteLineAsync(command);
        await _process.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
        return await NextAnswerAsync(AnswerTimeout, command);
    }

    private async Task<string> NextAnswerAsync(TimeSpan timeout, string what)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await _answers.Reader.ReadAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The measured node did not answer {what} within {timeout}. It wrote:\n{Describe()}");
        }
        catch (ChannelClosedException)
        {
            throw new InvalidOperationException($"The measured node exited before it answered {what}. It wrote:\n{Describe()}");
        }
    }

    private string Describe() => _output.IsEmpty ? "(nothing)" : string.Join('\n', _output);
}

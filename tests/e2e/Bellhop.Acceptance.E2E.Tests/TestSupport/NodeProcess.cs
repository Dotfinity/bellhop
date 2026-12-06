using System.Diagnostics;
using System.Threading.Channels;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// An acceptance app running as a process of its own, as it would in production: <c>dotnet App.dll</c>, configured
/// through its environment and command line only. Its logs are the console logger's JSON lines on stderr; the worker
/// and console apps answer <c>NodeCommands</c> on stdin and stdout. Everything it writes is kept in
/// <c>&lt;records&gt;/&lt;name&gt;.log</c>.
/// </summary>
/// <remarks>Not thread-safe for commands: one at a time.</remarks>
internal sealed class NodeProcess : IAsyncDisposable
{
    // Configuration the test process inherited would otherwise reach the app's host, or change its runtime.
    private static readonly string[] _inheritedPrefixes = ["Bellhop__", "Logging__", "ConnectionStrings__", "Acceptance__", "DOTNET_", "ASPNETCORE_"];

    private static readonly TimeSpan _startTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan _answerTimeout = TimeSpan.FromSeconds(60);

    private readonly Process _process;
    private readonly Channel<string> _answers = Channel.CreateUnbounded<string>();
    private readonly Lock _lock = new();
    private readonly List<LogLine> _logs = [];
    private readonly List<string> _output = [];
    private readonly StreamWriter _record;
    private readonly TaskCompletionSource<Uri> _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closed;

    private NodeProcess(string name, Process process, StreamWriter record)
    {
        Name = name;
        _process = process;
        _record = record;
    }

    public string Name { get; }

    public int Id => _process.Id;

    public bool HasExited => _process.HasExited;

    /// <summary>The address a web app listens on, once it has logged it.</summary>
    public Uri BaseAddress => _listening.Task.IsCompletedSuccessfully
        ? _listening.Task.Result
        : throw new InvalidOperationException($"{Name} has not logged the address it listens on.");

    public IReadOnlyList<LogLine> Logs
    {
        get
        {
            lock (_lock)
            {
                return [.. _logs];
            }
        }
    }

    /// <summary>Starts the app; <paramref name="ready"/> waits for the worker and console apps' <c>ready</c>, or a web app's address.</summary>
    public static async Task<NodeProcess> StartAsync(
        BuiltApp app,
        string name,
        string records,
        IReadOnlyDictionary<string, string> environment,
        IEnumerable<string>? arguments = null,
        bool ready = true)
    {
        var start = new ProcessStartInfo(CommandLine.DotNet)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(app.Assembly),
        };
        start.ArgumentList.Add(app.Assembly);
        foreach (var argument in arguments ?? [])
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var inherited in start.Environment.Keys.Where(k => _inheritedPrefixes.Any(p => k.StartsWith(p, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            start.Environment.Remove(inherited);
        }

        start.Environment["Logging__Console__FormatterName"] = "json";
        start.Environment["Logging__Console__LogToStandardErrorThreshold"] = "Trace";
        start.Environment["Logging__LogLevel__Default"] = "Information";
        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
        }

        var record = new StreamWriter(Path.Combine(records, name + ".log")) { AutoFlush = true };
        var process = new Process { StartInfo = start };
        var node = new NodeProcess(name, process, record);
        process.OutputDataReceived += (_, e) => node.Received(e.Data, stdout: true);
        process.ErrorDataReceived += (_, e) => node.Received(e.Data, stdout: false);
        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (ready)
            {
                await node.WaitReadyAsync(app.Name.StartsWith(DemoApps.Web, StringComparison.Ordinal));
            }
        }
        catch
        {
            await node.DisposeAsync();
            throw;
        }

        return node;
    }

    /// <summary>Waits for the app's <c>ready</c>, or for a web app, the address it listens on.</summary>
    public async Task WaitReadyAsync(bool web)
    {
        if (web)
        {
            await _listening.Task.WaitAsync(_startTimeout, AcceptanceRun.Ct);
            return;
        }

        (await AnswerAsync(_startTimeout)).Should().Be("ready", "{0} prints ready once its host has started", Name);
    }

    /// <summary>Sends one command and returns the line it answers.</summary>
    public async Task<string> AskAsync(string command)
    {
        await _process.StandardInput.WriteLineAsync(command);
        await _process.StandardInput.FlushAsync(AcceptanceRun.Ct);
        return await AnswerAsync(_answerTimeout);
    }

    /// <summary>The job id of an <c>enqueue</c>, <c>schedule-in</c> or <c>schedule-at</c> command's answer.</summary>
    public async Task<string> CreateAsync(string command)
    {
        var answer = await AskAsync(command);
        answer.Should().NotStartWith("error ", "{0} creates the job of \"{1}\"", Name, command);
        var words = answer.Split(' ');
        words.Should().HaveCount(2, "{0} answers \"{1}\" with the job's id, not \"{2}\"", Name, command, answer);
        words[0].Should().BeOneOf("enqueued", "scheduled");
        return words[1];
    }

    /// <summary>Waits until the app has logged a line that <paramref name="match"/> accepts, and returns the first.</summary>
    public async Task<LogLine> WaitForLogAsync(Func<LogLine, bool> match, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));
        while (true)
        {
            if (Logs.FirstOrDefault(match) is { } line)
            {
                return line;
            }

            if (_process.HasExited)
            {
                // Its last lines can still be on their way through the readers; WaitForExit returns once they are in.
                _process.WaitForExit();
                return Logs.FirstOrDefault(match) ?? throw new InvalidOperationException($"{Name} exited with {_process.ExitCode} before {what}.");
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {Name} {what}.");
            }

            await Task.Delay(50, AcceptanceRun.Ct);
        }
    }

    /// <summary>Waits until the app logged the Bellhop event <paramref name="eventId"/>.</summary>
    public Task<LogLine> WaitForEventAsync(int eventId, string what, TimeSpan? timeout = null) =>
        WaitForLogAsync(l => l.IsBellhop && l.EventId == eventId, what, timeout);

    /// <summary>Waits until the process exits by itself, and returns its exit code once its output is all read.</summary>
    public async Task<int> WaitForExitAsync(TimeSpan timeout)
    {
        await _process.WaitForExitAsync(AcceptanceRun.Ct).WaitAsync(timeout, AcceptanceRun.Ct);
        _process.WaitForExit();
        return _process.ExitCode;
    }

    /// <summary>Kills the process at once, as a crash or an OOM kill would: no shutdown runs.</summary>
    public async Task KillAsync()
    {
        _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync(AcceptanceRun.Ct);
    }

    /// <summary>Freezes the process, as a long pause would, until <see cref="ResumeAsync"/>; commands wait in its input meanwhile.</summary>
    public Task SuspendAsync() => ProcessSuspension.SuspendAsync(_process);

    public Task ResumeAsync() => ProcessSuspension.ResumeAsync(_process);

    /// <summary>Stops a worker or console app through its <c>stop</c> command, so its host shuts down gracefully.</summary>
    /// <returns>The exit code; -1 when the app did not exit within a minute and was killed.</returns>
    public async Task<int> StopAsync()
    {
        if (!_process.HasExited)
        {
            await _process.StandardInput.WriteLineAsync("stop");
            await _process.StandardInput.FlushAsync(AcceptanceRun.Ct);
        }

        try
        {
            await _process.WaitForExitAsync(AcceptanceRun.Ct).WaitAsync(TimeSpan.FromSeconds(60), AcceptanceRun.Ct);
        }
        catch (TimeoutException)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(CancellationToken.None);
            return -1;
        }

        // Returns once the readers have taken the last of the output, so the logs are complete.
        _process.WaitForExit();
        return _process.ExitCode;
    }

    /// <summary>Fails the test if anything the app wrote so far holds <paramref name="secret"/>.</summary>
    public void ShouldNeverHaveWritten(string secret, string because)
    {
        List<string> output;
        lock (_lock)
        {
            output = [.. _output];
        }

        output.Should().NotContain(line => line.Contains(secret, StringComparison.Ordinal), because);
    }

    /// <summary>
    /// Kills the process if it still runs. A process already gone is no error, so it cannot hide a failure already
    /// thrown; a kill the system refuses throws its <see cref="System.ComponentModel.Win32Exception"/>.
    /// </summary>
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
            lock (_lock)
            {
                _closed = true;
                _record.Dispose();
            }
        }
    }

    private async Task<string> AnswerAsync(TimeSpan timeout)
    {
        try
        {
            return await _answers.Reader.ReadAsync(AcceptanceRun.Ct).AsTask().WaitAsync(timeout, AcceptanceRun.Ct);
        }
        catch (ChannelClosedException exception)
        {
            throw new InvalidOperationException($"{Name} closed its output, exit code {(_process.HasExited ? _process.ExitCode : "none yet")}.", exception);
        }
    }

    private void Received(string? line, bool stdout)
    {
        if (line is null)
        {
            if (stdout)
            {
                _answers.Writer.TryComplete();
            }
            else
            {
                _listening.TrySetException(new InvalidOperationException($"{Name} closed its output before it logged the address it listens on."));
            }

            return;
        }

        var log = stdout ? null : LogLine.Parse(line);
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            _output.Add(line);
            _record.WriteLine(stdout ? "> " + line : line);
            if (log is not null)
            {
                _logs.Add(log);
            }
        }

        if (stdout)
        {
            _answers.Writer.TryWrite(line);
        }
        else if (log is { EventId: 14, Category: "Microsoft.Hosting.Lifetime" } && log.State.TryGetValue("address", out var address))
        {
            _listening.TrySetResult(new Uri(address));
        }
    }
}

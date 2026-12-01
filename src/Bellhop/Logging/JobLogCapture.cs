using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Logging;

/// <summary>
/// One run's captured log: takes the lines written during the run at or above the capture level and appends them to the
/// job's log as the run writes them, keeping the first lines up to the limit and marking the log where it was cut.
/// </summary>
/// <remarks>
/// <para>
/// At most one append is in flight; a line taken while none is starts one, which goes on writing what gathered meanwhile
/// until nothing is left, so lines written under load go in batches. The lines it holds never exceed the limit, as it
/// counts every line it takes. The writes run outside the run's execution context, so what the store and Bellhop log
/// while writing is never captured back into the log, and with no cancellation, so a cancelled run's lines are still
/// stored.
/// </para>
/// <para>
/// The first line that does not fit ends the capture: the lines before it are stored with the mark. A line that cannot be
/// read, as its formatter or a value's ToString threw, is kept as a line that names only the exception's type, counted
/// against the limit like any line, and is not logged. A failed append is not retried, as an append whose answer was lost
/// may have been stored and a retry would store its lines twice: the run's later lines are dropped and, at close, the log
/// is marked where it was cut. Safe to call from several threads.
/// </para>
/// <para>
/// The job's [Sensitive] payload values are masked in every line it takes, by the masker the run gives it. Once closed it
/// lets go of the masker, as work the handler started that outlives the run can keep the capture reachable through the
/// job's log scope.
/// </para>
/// <para>
/// A run that no longer holds the job, such as one its worker abandoned or whose lease was lost, loses the lines it still
/// buffers or is writing, without a mark: the store refuses its appends.
/// </para>
/// </remarks>
internal sealed class JobLogCapture(
    IJobStore store,
    JobId jobId,
    string leaseToken,
    int attempt,
    LogLevel level,
    long limit,
    SensitiveValueMasker? masker,
    TimeProvider time,
    ILogger logger)
{
    private readonly object _gate = new();
    private SensitiveValueMasker? _masker = masker;
    private volatile bool _accepting = true;
    private List<JobLogLine> _buffer = [];
    private long _taken;
    private bool _markDue;
    private bool _stopped;
    private bool _writeFailed;
    private bool _finalMarkTried;
    private bool _closing;
    private bool _writing;
    private Task _writes = Task.CompletedTask;

    // Only the one write loop running reads or sets them.
    private bool _truncationLogged;
    private bool _failureLogged;

    /// <summary>Whether a line at <paramref name="lineLevel"/> would be taken now.</summary>
    public bool Accepts(LogLevel lineLevel) => _accepting && lineLevel >= level && lineLevel < LogLevel.None;

    /// <summary>Takes one line the run wrote. Never throws into the application's logging call.</summary>
    public void Write<TState>(
        LogLevel lineLevel, string category, TState state, Exception? exception, Func<TState, Exception?, string>? formatter)
    {
        if (!Accepts(lineLevel))
        {
            return;
        }

        var at = time.GetUtcNow();
        JobLogLine? line;
        try
        {
            // What is left can only shrink, so a line over it now could not fit later either.
            var left = limit - Interlocked.Read(ref _taken);
            line = JobLogLineBuilder.Build(at, lineLevel, category, state, exception, formatter, attempt, left, _masker);
        }
        catch (Exception unread)
        {
            line = JobLogLineBuilder.Unreadable(at, lineLevel, category, unread, attempt);
        }

        var size = line?.Size ?? 0;
        lock (_gate)
        {
            if (!_accepting)
            {
                return;
            }

            if (line is null || size > limit - _taken)
            {
                _accepting = false;
                _markDue = true;
            }
            else
            {
                _buffer.Add(line);
                Interlocked.Add(ref _taken, size);
            }

            StartWritesLocked();
        }
    }

    /// <summary>
    /// Ends the capture once the run's handler has returned: later lines are not taken, and the lines taken are stored,
    /// with the mark when one is due, before it completes. Never throws.
    /// </summary>
    public async Task CloseAsync()
    {
        Task writes;
        lock (_gate)
        {
            _accepting = false;
            _closing = true;
            if (_buffer.Count > 0 || _markDue || (_writeFailed && !_finalMarkTried))
            {
                StartWritesLocked();
            }

            writes = _writes;
        }

        // The writes handle and log their own failures; only a logging provider that throws could fault them.
        await writes.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        // A line being built meanwhile, perhaps without the masker, is refused under the gate: no line is accepted now.
        lock (_gate)
        {
            _masker = null;
            _buffer = [];
        }
    }

    private void StartWritesLocked()
    {
        if (_writing)
        {
            return;
        }

        _writing = true;
        if (ExecutionContext.IsFlowSuppressed())
        {
            _writes = Task.Run(WriteAllAsync);
            return;
        }

        using (ExecutionContext.SuppressFlow())
        {
            _writes = Task.Run(WriteAllAsync);
        }
    }

    private async Task WriteAllAsync()
    {
        while (true)
        {
            List<JobLogLine> lines = [];
            bool truncated;
            var finalMark = false;
            lock (_gate)
            {
                if (!_stopped && (_buffer.Count > 0 || _markDue))
                {
                    (lines, _buffer) = (_buffer, []);
                    (truncated, _markDue) = (_markDue, false);
                }
                else if (_stopped && _writeFailed && _closing && !_finalMarkTried)
                {
                    _finalMarkTried = true;
                    (truncated, finalMark) = (true, true);
                }
                else
                {
                    _writing = false;
                    return;
                }
            }

            await AppendAsync(lines, truncated, finalMark).ConfigureAwait(false);
        }
    }

    /// <summary>Appends one batch; stops the capture when the store keeps nothing more of the run, and never throws.</summary>
    /// <param name="lines">The lines taken since the last append.</param>
    /// <param name="truncated">Whether the capture dropped lines after these, so the log is to be marked.</param>
    /// <param name="finalMark">Whether this is the last append after a failed one, with no lines, to mark the cut.</param>
    private async Task AppendAsync(List<JobLogLine> lines, bool truncated, bool finalMark)
    {
        JobLogAppendOutcome outcome;
        try
        {
            var append = new JobLogAppend { Lines = lines, Truncated = truncated, Limit = limit };
            outcome = await (store.AppendJobLogAsync(jobId, leaseToken, append, CancellationToken.None)
                ?? throw new InvalidOperationException("The store returned no task for the log append.")).ConfigureAwait(false);
        }
        catch (Exception) when (finalMark)
        {
            // The failure that made the mark due is logged, and its message says the mark is written only when the store
            // can still be written; this one adds nothing to it.
            return;
        }
        catch (Exception exception)
        {
            Stop(writeFailed: true);
            LogFailure(exception);
            return;
        }

        if (outcome == JobLogAppendOutcome.Appended)
        {
            return;
        }

        // Truncated: the log keeps nothing more. NotHeld: the run no longer holds the job, which the lease handling logs.
        Stop(writeFailed: false);
        if (outcome == JobLogAppendOutcome.Truncated && !_truncationLogged && !_failureLogged)
        {
            _truncationLogged = true;
            BellhopLog.CapturedLogTruncated(logger, jobId, limit, attempt);
        }
    }

    private void Stop(bool writeFailed)
    {
        lock (_gate)
        {
            _accepting = false;
            _stopped = true;
            _writeFailed |= writeFailed;
            _buffer = [];
        }
    }

    private void LogFailure(Exception exception)
    {
        if (!_failureLogged)
        {
            _failureLogged = true;
            BellhopLog.CapturedLogWriteFailed(logger, jobId, exception);
        }
    }
}

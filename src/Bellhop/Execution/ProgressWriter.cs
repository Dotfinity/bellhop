using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Execution;

/// <summary>
/// Writes one run's progress reports to the store, latest wins: at most one write is in flight, and a report made
/// meanwhile replaces any report still waiting, so a handler reporting in a tight loop costs a write per store round trip,
/// not one per report. A report's task completes once that report, or a later one, has been written or dropped.
/// </summary>
/// <remarks>
/// Progress is informational, so a report never fails the handler: one the store refuses, because the run no longer
/// holds the job, ends every later report of the run without a store call, and one the store cannot write is dropped.
/// Both are logged. Only the cancellation of the run's token cancels a report's task. Safe to call from several threads.
/// A message is stored with the payload's [Sensitive] values masked by <paramref name="masker"/>.
/// <para>
/// The run closes it once the handler has returned, before its outcome is written, so a report the handler did not await
/// never races that write: the report still waiting is dropped, the write in flight is awaited and a refusal of it is
/// not logged, and a later report completes at once without a store call.
/// </para>
/// </remarks>
internal sealed class ProgressWriter(
    IJobStore store, JobId jobId, string leaseToken, SensitiveValueMasker? masker, ILogger logger, CancellationToken ct)
{
    private readonly object _gate = new();
    private bool _writing;
    private bool _refused;
    private bool _closed;

    // Completed once the write in flight when the writer was closed has ended.
    private TaskCompletionSource? _idle;

    // The report waiting for the write in flight to end, and the completion every report it replaced shares with it.
    private Report? _pending;
    private TaskCompletionSource? _pendingWritten;

    // Only the one write in flight reads or sets it.
    private bool _failureLogged;

    /// <summary>Takes a report the handler made, already checked as a store keeps it.</summary>
    public Task ReportAsync(double fraction, string? message)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled(ct);
        }

        var report = new Report(fraction, Masked(message));
        lock (_gate)
        {
            if (_refused || _closed)
            {
                return Task.CompletedTask;
            }

            if (_writing)
            {
                _pending = report;
                _pendingWritten ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _pendingWritten.Task;
            }

            _writing = true;
        }

        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Started in the handler's flow, as nothing is in flight, so what Bellhop logs about the write, such as a refusal,
        // is captured into the job's log too. It ends only once no report waits, and never throws.
        _ = WriteAllAsync(report, written);
        return written.Task;
    }

    /// <summary>
    /// Ends the run's reports once its handler has returned: drops the report still waiting, completing its task, and
    /// completes once the write in flight has ended. Never throws.
    /// </summary>
    public async Task CloseAsync()
    {
        TaskCompletionSource? dropped;
        Task idle;
        lock (_gate)
        {
            _closed = true;
            (dropped, _pending, _pendingWritten) = (_pendingWritten, null, null);
            idle = _writing ? (_idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task : Task.CompletedTask;
        }

        dropped?.SetResult();
        await idle.ConfigureAwait(false);
    }

    private async Task WriteAllAsync(Report report, TaskCompletionSource written)
    {
        while (true)
        {
            var cancelled = !await TryWriteAsync(report).ConfigureAwait(false);
            TaskCompletionSource? next;
            TaskCompletionSource? dropped = null;
            TaskCompletionSource? idle = null;
            lock (_gate)
            {
                next = _pendingWritten;
                var waiting = _pending;
                (_pending, _pendingWritten) = (null, null);
                if (waiting is { } latest && !_refused && !cancelled)
                {
                    report = latest;
                }
                else
                {
                    (dropped, next) = (next, null);
                    (idle, _idle) = (_idle, null);
                    _writing = false;
                }
            }

            Complete(written, cancelled);
            if (next is null)
            {
                if (dropped is not null)
                {
                    Complete(dropped, cancelled);
                }

                idle?.SetResult();
                return;
            }

            written = next;
        }
    }

    /// <summary>Writes one report; false only when the run's token cancelled the write.</summary>
    private async Task<bool> TryWriteAsync(Report report)
    {
        try
        {
            var held = await (store.SetJobProgressAsync(jobId, leaseToken, report.Fraction, report.Message, ct)
                ?? throw new InvalidOperationException("The store returned no task for the progress report.")).ConfigureAwait(false);
            if (!held)
            {
                bool closed;
                lock (_gate)
                {
                    _refused = true;
                    closed = _closed;
                }

                // Once closed, the outcome may already be written, as a worker that abandoned the handler writes it without
                // waiting for the handler: the refusal is expected.
                if (!closed)
                {
                    BellhopLog.StaleProgressRefused(logger, jobId);
                }
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            if (_failureLogged)
            {
                BellhopLog.ProgressWriteStillFailing(logger, jobId, exception);
            }
            else
            {
                _failureLogged = true;
                BellhopLog.ProgressWriteFailed(logger, jobId, exception);
            }

            return true;
        }
    }

    /// <summary>
    /// The message with the sensitive values masked, kept as a store keeps a progress message: the mask can be longer than
    /// a short value, so the text is cut to the limit again, never between the halves of a pair.
    /// </summary>
    private string? Masked(string? message)
    {
        if (masker is null || string.IsNullOrEmpty(message))
        {
            return message;
        }

        // Repaired: a value that is half of a surrogate pair would leave the other half unpaired.
        var masked = StoreText.Repair(masker.Mask(message));
        if (masked.Length <= JobProgress.MaxMessageLength)
        {
            return masked;
        }

        var keep = JobProgress.MaxMessageLength;
        if (char.IsHighSurrogate(masked[keep - 1]))
        {
            keep--;
        }

        return masked[..keep];
    }

    private void Complete(TaskCompletionSource written, bool cancelled)
    {
        if (cancelled)
        {
            written.SetCanceled(ct);
        }
        else
        {
            written.SetResult();
        }
    }

    private readonly record struct Report(double Fraction, string? Message);
}

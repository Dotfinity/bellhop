using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Events;

/// <summary>
/// Calls every registered <see cref="IJobEvents"/> with an event, after the transition's store write committed. It never
/// throws: an observer that fails is logged with the job's id, or the recurring job's name, and changes nothing. A job
/// that finished also wakes this node's waits for it, observed or not, and a dead-letter is handed to this node's alerts
/// duty, when it has the alerts registration.
/// </summary>
internal sealed class JobEventDispatcher(
    IServiceProvider services,
    IServiceScopeFactory scopes,
    JobContextAccessor accessor,
    JobCompletions completions,
    ILogger<JobEventDispatcher> logger)
{
    // With no observer registered, a transition costs no scope. A container that cannot tell is asked every time.
    private readonly bool _observed =
        services.GetService<IServiceProviderIsService>() is not { } registered || registered.IsService(typeof(IJobEvents));

    // Resolved on the first dead-letter, not here: the duty is the alerts registration's, and null without it. A failed
    // resolution is not kept, so the next dead-letter tries again.
    private readonly Lazy<NotificationDuty?> _alerts = new(services.GetService<NotificationDuty>, LazyThreadSafetyMode.PublicationOnly);

    public Task EnqueuedAsync(JobEvent jobEvent, CancellationToken ct) =>
        RaiseAsync(jobEvent, nameof(IJobEvents.OnEnqueued), static (observer, e, ct) => observer.OnEnqueued(e, ct), ct);

    public Task StartedAsync(JobEvent jobEvent, CancellationToken ct) =>
        RaiseAsync(jobEvent, nameof(IJobEvents.OnStarted), static (observer, e, ct) => observer.OnStarted(e, ct), ct);

    public Task SucceededAsync(JobEvent jobEvent, CancellationToken ct) =>
        FinishedAsync(jobEvent, nameof(IJobEvents.OnSucceeded), static (observer, e, ct) => observer.OnSucceeded(e, ct), ct);

    public Task FailedAsync(JobEvent jobEvent, CancellationToken ct) =>
        RaiseAsync(jobEvent, nameof(IJobEvents.OnFailed), static (observer, e, ct) => observer.OnFailed(e, ct), ct);

    // As FinishedAsync, with the alerts hand-off after the wake-up and before the shortcut for a node without observers:
    // the rules that watch dead-lettering fire either way.
    public Task DeadLetteredAsync(JobEvent jobEvent, CancellationToken ct)
    {
        completions.Signal(jobEvent.JobId);
        QueueForAlerts(jobEvent.JobId);
        return RaiseAsync(jobEvent, nameof(IJobEvents.OnDeadLettered), static (observer, e, ct) => observer.OnDeadLettered(e, ct), ct);
    }

    public Task CancelledAsync(JobEvent jobEvent, CancellationToken ct) =>
        FinishedAsync(jobEvent, nameof(IJobEvents.OnCancelled), static (observer, e, ct) => observer.OnCancelled(e, ct), ct);

    /// <summary>Raises <see cref="IJobEvents.OnRecurringMissed"/>; an observer that fails is logged with the recurring job's name.</summary>
    public Task RecurringMissedAsync(RecurringMissedEvent missed, CancellationToken ct) =>
        !_observed
            ? Task.CompletedTask
            : RaiseAsync(missed, new Subject(null, missed.RecurringJobName), nameof(IJobEvents.OnRecurringMissed), static (observer, e, ct) => observer.OnRecurringMissed(e, ct), ct);

    // Before the shortcut for a node without observers: the waits are woken either way.
    private Task FinishedAsync(
        JobEvent jobEvent, string eventName, Func<IJobEvents, JobEvent, CancellationToken, Task> call, CancellationToken ct)
    {
        completions.Signal(jobEvent.JobId);
        return RaiseAsync(jobEvent, eventName, call, ct);
    }

    private void QueueForAlerts(JobId jobId)
    {
        try
        {
            _alerts.Value?.DeadLettered(jobId);
        }
        catch (Exception exception)
        {
            BellhopLog.NotificationDeadLetterNotQueued(logger, jobId, exception);
        }
    }

    private Task RaiseAsync(
        JobEvent jobEvent, string eventName, Func<IJobEvents, JobEvent, CancellationToken, Task> call, CancellationToken ct) =>
        !_observed ? Task.CompletedTask : RaiseAsync(jobEvent, new Subject(jobEvent.JobId, null), eventName, call, ct);

    private async Task RaiseAsync<TEvent>(
        TEvent raised, Subject subject, string eventName, Func<IJobEvents, TEvent, CancellationToken, Task> call, CancellationToken ct)
    {
        // An enqueue made by a handler raises its event in the handler's flow; an observer runs outside the execution,
        // so a job it creates gets no parent.
        accessor.Suppress();

        AsyncServiceScope scope;
        IJobEvents[] observers;
        try
        {
            scope = scopes.CreateAsyncScope();
        }
        catch (Exception exception)
        {
            Unresolved(subject, eventName, exception);
            return;
        }

        try
        {
            try
            {
                observers = [.. scope.ServiceProvider.GetServices<IJobEvents>()];
            }
            catch (Exception exception)
            {
                Unresolved(subject, eventName, exception);
                return;
            }

            foreach (var observer in observers)
            {
                try
                {
                    var running = call(observer, raised, ct)
                        ?? throw new InvalidOperationException($"{observer.GetType().FullName}.{eventName} returned no task.");
                    await running.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    ObserverFailed(subject, eventName, observer.GetType().FullName ?? observer.GetType().Name, exception);
                }
            }
        }
        finally
        {
            try
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                ScopeDisposalFailed(subject, eventName, exception);
            }
        }
    }

    private void ObserverFailed(Subject subject, string eventName, string observer, Exception exception)
    {
        if (subject.JobId is { } jobId)
        {
            BellhopLog.JobEventObserverFailed(logger, jobId, eventName, observer, exception);
        }
        else
        {
            BellhopLog.RecurringEventObserverFailed(logger, subject.RecurringJobName!, eventName, observer, exception);
        }
    }

    private void Unresolved(Subject subject, string eventName, Exception exception)
    {
        if (subject.JobId is { } jobId)
        {
            BellhopLog.JobEventObserversUnresolved(logger, jobId, eventName, exception);
        }
        else
        {
            BellhopLog.RecurringEventObserversUnresolved(logger, subject.RecurringJobName!, eventName, exception);
        }
    }

    private void ScopeDisposalFailed(Subject subject, string eventName, Exception exception)
    {
        if (subject.JobId is { } jobId)
        {
            BellhopLog.JobEventScopeDisposalFailed(logger, jobId, eventName, exception);
        }
        else
        {
            BellhopLog.RecurringEventScopeDisposalFailed(logger, subject.RecurringJobName!, eventName, exception);
        }
    }

    /// <summary>What an event is about, which its failures are logged with: a job, or a recurring job.</summary>
    private readonly record struct Subject(JobId? JobId, string? RecurringJobName);
}

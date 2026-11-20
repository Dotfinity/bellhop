using Bellhop.Execution;
using Bellhop.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Events;

/// <summary>
/// Calls every registered <see cref="IJobEvents"/> with an event, after the transition's store write committed. It never
/// throws: an observer that fails is logged with the job's id, or the recurring job's name, and changes nothing.
/// </summary>
internal sealed class JobEventDispatcher(
    IServiceProvider services, IServiceScopeFactory scopes, JobContextAccessor accessor, ILogger<JobEventDispatcher> logger)
{
    // With no observer registered, a transition costs no scope. A container that cannot tell is asked every time.
    private readonly bool _observed =
        services.GetService<IServiceProviderIsService>() is not { } registered || registered.IsService(typeof(IJobEvents));

    public Task EnqueuedAsync(JobEvent jobEvent, CancellationToken ct) =>
        RaiseAsync(jobEvent, nameof(IJobEvents.OnEnqueued), static (observer, e, ct) => observer.OnEnqueued(e, ct), ct);

    public Task StartedAsync(JobEvent jobEvent, CancellationToken ct) =>
        RaiseAsync(jobEvent, nameof(IJobEvents.OnStarted), static (observer, e, ct) => observer.OnStarted(e, ct), ct);

    public Task SucceededAsync(JobEvent jobEvent, CancellationToken ct) =>
        RaiseAsync(jobEvent, nameof(IJobEvents.OnSucceeded), static (observer, e, ct) => observer.OnSucceeded(e, ct), ct);

    public Task FailedAsync(JobEvent jobEvent, CancellationToken ct) =>
        RaiseAsync(jobEvent, nameof(IJobEvents.OnFailed), static (observer, e, ct) => observer.OnFailed(e, ct), ct);

    public Task DeadLetteredAsync(JobEvent jobEvent, CancellationToken ct) =>
        RaiseAsync(jobEvent, nameof(IJobEvents.OnDeadLettered), static (observer, e, ct) => observer.OnDeadLettered(e, ct), ct);

    public Task CancelledAsync(JobEvent jobEvent, CancellationToken ct) =>
        RaiseAsync(jobEvent, nameof(IJobEvents.OnCancelled), static (observer, e, ct) => observer.OnCancelled(e, ct), ct);

    /// <summary>Raises <see cref="IJobEvents.OnRecurringMissed"/>; an observer that fails is logged with the recurring job's name.</summary>
    public Task RecurringMissedAsync(RecurringMissedEvent missed, CancellationToken ct) =>
        !_observed ? Task.CompletedTask : RaiseAsync(
            missed,
            nameof(IJobEvents.OnRecurringMissed),
            static (observer, e, ct) => observer.OnRecurringMissed(e, ct),
            new Failures(
                (eventName, observer, exception) => BellhopLog.RecurringEventObserverFailed(logger, missed.RecurringJobName, eventName, observer, exception),
                (eventName, exception) => BellhopLog.RecurringEventObserversUnresolved(logger, missed.RecurringJobName, eventName, exception),
                (eventName, exception) => BellhopLog.RecurringEventScopeDisposalFailed(logger, missed.RecurringJobName, eventName, exception)),
            ct);

    private Task RaiseAsync(
        JobEvent jobEvent, string eventName, Func<IJobEvents, JobEvent, CancellationToken, Task> call, CancellationToken ct) =>
        !_observed ? Task.CompletedTask : RaiseAsync(
            jobEvent,
            eventName,
            call,
            new Failures(
                (name, observer, exception) => BellhopLog.JobEventObserverFailed(logger, jobEvent.JobId, name, observer, exception),
                (name, exception) => BellhopLog.JobEventObserversUnresolved(logger, jobEvent.JobId, name, exception),
                (name, exception) => BellhopLog.JobEventScopeDisposalFailed(logger, jobEvent.JobId, name, exception)),
            ct);

    private async Task RaiseAsync<TEvent>(
        TEvent raised, string eventName, Func<IJobEvents, TEvent, CancellationToken, Task> call, Failures failures, CancellationToken ct)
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
            failures.Unresolved(eventName, exception);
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
                failures.Unresolved(eventName, exception);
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
                    failures.ObserverFailed(eventName, observer.GetType().FullName ?? observer.GetType().Name, exception);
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
                failures.ScopeDisposalFailed(eventName, exception);
            }
        }
    }

    /// <summary>How each way an event can fail is logged, naming what the event is about.</summary>
    private sealed record Failures(
        Action<string, string, Exception> ObserverFailed, Action<string, Exception> Unresolved, Action<string, Exception> ScopeDisposalFailed);
}

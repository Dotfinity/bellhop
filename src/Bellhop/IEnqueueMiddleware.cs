using Bellhop.Jobs;

namespace Bellhop;

/// <summary>
/// Stamps the jobs an application creates: tags, typed parameters such as a tenant id, or other correlation data, set
/// on each job before it is stored.
/// </summary>
/// <remarks>
/// <para>
/// Register it in dependency injection as a singleton, for example
/// <c>services.AddSingleton&lt;IEnqueueMiddleware, TenantStamp&gt;()</c>. It is resolved from the root service provider
/// on every creating call: a scoped registration is not supported, and a disposable transient one would be kept until
/// the host stops. Every registered middleware runs, in registration
/// order, once for each job created through <see cref="IJobClient"/>, also from a handler: EnqueueAsync, both
/// ScheduleAsync overloads, each job of EnqueueManyAsync, ContinueWithAsync, each step of ChainAsync, and each member
/// and batch continuation of CreateBatchAsync.
/// </para>
/// <para>
/// It runs before the store is asked, and every job of a call is prepared before any is stored, so an exception it
/// throws fails the call and stores nothing. It does not run for jobs Bellhop creates itself, such as the occurrences
/// of recurring jobs; those carry their job type's <see cref="Attributes.TagAttribute"/> tags only.
/// </para>
/// </remarks>
public interface IEnqueueMiddleware
{
    /// <summary>Stamps one job before it is stored.</summary>
    /// <param name="ctx">The job about to be stored, with the tags and parameters it will be stored with.</param>
    /// <param name="ct">The creating call's token.</param>
    /// <returns>A task that completes when the job is stamped.</returns>
    Task OnEnqueueAsync(EnqueueContext ctx, CancellationToken ct);
}

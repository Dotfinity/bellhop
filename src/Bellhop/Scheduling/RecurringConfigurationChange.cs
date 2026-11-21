using System.Collections.Frozen;

namespace Bellhop.Scheduling;

/// <summary>
/// A reload of configuration section <c>Bellhop:RecurringJobs</c> as <see cref="DeclaredRecurringJobs"/> built it: the
/// configured jobs before it, and after it when every entry is valid, or what is wrong.
/// </summary>
/// <param name="Changes">How many reloads had been noted when it was built; applying it settles those.</param>
/// <param name="Previous">The jobs declared in configuration before the reload.</param>
/// <param name="Configured">The jobs the reloaded configuration declares; null when it has problems.</param>
/// <param name="Problems">What is wrong with the reloaded configuration, each naming its job; empty when nothing is.</param>
internal sealed record RecurringConfigurationChange(
    int Changes,
    FrozenDictionary<string, DeclaredRecurringJob> Previous,
    FrozenDictionary<string, DeclaredRecurringJob>? Configured,
    IReadOnlyList<string> Problems);

namespace Bellhop.Scheduling;

/// <summary>One recurring job of configuration section <c>Bellhop:RecurringJobs</c>, as configuration has it.</summary>
/// <param name="Name">The recurring job's name: the entry's key.</param>
/// <param name="Settings">
/// Each setting that has a value, by its key relative to the entry, compared ignoring case as configuration keys are; a
/// key with a colon is a setting nested in another.
/// </param>
internal sealed record RecurringJobEntry(string Name, IReadOnlyDictionary<string, string> Settings);

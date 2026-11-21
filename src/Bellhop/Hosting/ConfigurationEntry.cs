namespace Bellhop.Hosting;

/// <summary>One child section of a keyed configuration section, such as one job of <c>Bellhop:RecurringJobs</c>, as configuration has it.</summary>
/// <param name="Name">The entry's key: the name of what it defines.</param>
/// <param name="Settings">
/// Each setting that has a value, by its key relative to the entry, compared ignoring case as configuration keys are; a
/// key with a colon is a setting nested in another.
/// </param>
internal sealed record ConfigurationEntry(string Name, IReadOnlyDictionary<string, string> Settings);

namespace Bellhop.Docs.Tests.TestSupport;

/// <summary>An options type's section on the option reference page.</summary>
/// <param name="Name">The type's name, as the section's heading gives it.</param>
/// <param name="Line">The heading's line.</param>
/// <param name="ConfigurationSection">The configuration section the type is read from, such as Bellhop:Worker; null when the page names none.</param>
/// <param name="Options">The option names of the section's rows, in page order.</param>
internal sealed record ListedType(string Name, int Line, string? ConfigurationSection, IReadOnlyList<string> Options);

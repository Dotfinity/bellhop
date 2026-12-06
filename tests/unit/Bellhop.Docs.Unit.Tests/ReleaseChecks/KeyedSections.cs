using System.Text.RegularExpressions;

namespace Bellhop.Docs.Tests.ReleaseChecks;

/// <summary>
/// The configuration keys of the sections whose entries an application names itself, such as Bellhop:RecurringJobs,
/// one child section per recurring job: <c>section:&lt;name&gt;:Setting</c> for each setting the section's reader
/// accepts. No options type binds them, so the option reference does not list them; they are read from the source of
/// the section's SectionPath constant and of its reader's keys array (<c>_keys</c>; <c>Keys</c> in the baseline, written
/// before the private field naming rule), which both the build and the release baseline have. A source whose shape this reading does not know fails it, so the check cannot pass by reading nothing.
/// </summary>
internal static partial class KeyedSections
{
    public const string Entry = "<name>";

    /// <summary>Each keyed section's source files: the file declaring its SectionPath, and its reader's, declaring its keys array.</summary>
    public static readonly IReadOnlyList<(string Section, string Reader)> Sources =
    [
        ("src/Bellhop/Scheduling/RecurringJobsConfiguration.cs", "src/Bellhop/Scheduling/ConfiguredRecurringJobReader.cs"),
        ("src/Bellhop/Notifications/NotificationRulesConfiguration.cs", "src/Bellhop/Notifications/ConfiguredNotificationRuleReader.cs"),
        ("src/Bellhop/Notifications/NotificationChannelsConfiguration.cs", "src/Bellhop/Notifications/ConfiguredNotificationChannelReader.cs"),
    ];

    /// <summary>Every keyed section's keys, each with the reader and setting it comes from, in the form <see cref="OptionKeys.Of"/> gives.</summary>
    /// <param name="readFile">Reads a file of the version compared, by its path relative to the root with forward slashes.</param>
    public static IReadOnlyList<(string Key, string Option)> Of(Func<string, string> readFile) =>
        [.. Sources.SelectMany(source =>
        {
            var section = SectionPath(source.Section, readFile(source.Section));
            var reader = System.IO.Path.GetFileNameWithoutExtension(source.Reader);
            return SettingKeys(source.Reader, readFile(source.Reader)).Select(setting => ($"{section}:{Entry}:{setting}", $"{reader}'s setting {setting}"));
        })];

    /// <summary>The value of the file's <c>const string SectionPath</c>.</summary>
    public static string SectionPath(string file, string source) =>
        SectionPathPattern().Matches(source) is [var match]
            ? match.Groups["path"].Value
            : throw new InvalidDataException($"{file} declares no single const string SectionPath = \"...\"; teach {nameof(KeyedSections)} its new shape.");

    /// <summary>
    /// The settings in the file's keys array, in order: each a string literal, a <c>nameof(...)</c>, or the name of
    /// a <c>const string</c> of the same file.
    /// </summary>
    public static IReadOnlyList<string> SettingKeys(string file, string source)
    {
        if (KeysPattern().Matches(source) is not [var keys])
        {
            throw new InvalidDataException($"{file} declares no single _keys = [ ... ] array; teach {nameof(KeyedSections)} its new shape.");
        }

        var settings = new List<string>();
        foreach (var item in keys.Groups["items"].Value.Split(',').Select(item => item.Trim()).Where(item => item.Length > 0))
        {
            settings.Add(item switch
            {
                _ when LiteralPattern().Match(item) is { Success: true } literal => literal.Groups["value"].Value,
                _ when NameOfPattern().Match(item) is { Success: true } nameOf => nameOf.Groups["name"].Value,
                _ when IdentifierPattern().IsMatch(item) && ConstantPattern(item).Match(source) is { Success: true } constant => constant.Groups["value"].Value,
                _ => throw new InvalidDataException($"{file}: the _keys item {item} is not a string literal, a nameof or a const string of the file; teach {nameof(KeyedSections)} to read it."),
            });
        }

        return settings;
    }

    private static Regex ConstantPattern(string name) =>
        new($@"const\s+string\s+{Regex.Escape(name)}\s*=\s*""(?<value>[^""]*)""\s*;", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    [GeneratedRegex(@"const\s+string\s+SectionPath\s*=\s*""(?<path>[^""]+)""\s*;")]
    private static partial Regex SectionPathPattern();

    [GeneratedRegex(@"\b(?:Keys|_keys)\s*=\s*\[(?<items>[^\]]*)\]\s*;")]
    private static partial Regex KeysPattern();

    [GeneratedRegex(@"^""(?<value>[^""]*)""$")]
    private static partial Regex LiteralPattern();

    [GeneratedRegex(@"^nameof\((?:[\w.]+\.)?(?<name>\w+)\)$")]
    private static partial Regex NameOfPattern();

    [GeneratedRegex(@"^\w+$")]
    private static partial Regex IdentifierPattern();
}

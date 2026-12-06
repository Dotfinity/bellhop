using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Bellhop.Docs.Tests.TestSupport;
using Microsoft.Extensions.Logging;

namespace Bellhop.Docs.Tests.Pages;

/// <summary>
/// The event id catalogue on docs/event-ids.md is the code's: every <c>[LoggerMessage]</c> method of every type in every
/// package under src/, whatever class it is in, has its row, and no row is left for an event the code no longer has.
/// </summary>
public sealed partial class EventIdCatalogueTests
{
    private const string _page = "docs/event-ids.md";
    private const string _begin = "<!-- event-ids:begin -->";
    private const string _end = "<!-- event-ids:end -->";

    // Each package logs in a range of its own, so ids picked in parallel by two packages cannot clash. Bellhop.Testing
    // logs nothing of its own: its harness runs the core's node.
    private static readonly (string Package, int First, int Last)[] _ranges =
    [
        ("Bellhop", 1000, 2999),
        ("Bellhop.Dashboard", 3000, 3999),
        ("Bellhop.PostgreSql", 4000, 4099),
        ("Bellhop.SqlServer", 4100, 4199),
        ("Bellhop.Sqlite", 4200, 4299),
        ("Bellhop.Redis", 4300, 4399),
    ];

    private static readonly Lazy<(IReadOnlyList<Assembly> Assemblies, IReadOnlyList<Event> Events)> _read = new(ReadEvents);

    private static IReadOnlyList<Event> Events => _read.Value.Events;

    [Fact]
    [Trait("Req", "NFR-51")]
    public void TheCataloguePublishedOnThePage_IsTheOneTheCodeDefines()
    {
        var generated = Catalogue(Events);
        if (Difference(Section(Repository.Read(_page)), generated) is not { } difference)
        {
            return;
        }

        var output = Path.Combine(Repository.Root, "artifacts", "docs", "event-ids.generated.md");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output, generated + "\n");
        Assert.Fail($"{difference} The catalogue the code defines is in {output}: paste it between {_begin} and {_end}.");
    }

    [Fact]
    [Trait("Req", "NFR-51")]
    public void TheEventsRead_AreThoseOfExactlyThePackagesUnderSrc()
    {
        SourcePackages.Names.Should().Contain(["Bellhop", "Bellhop.Dashboard", "Bellhop.PostgreSql", "Bellhop.Redis", "Bellhop.SqlServer", "Bellhop.Sqlite", "Bellhop.Testing"]);
        _read.Value.Assemblies.Select(assembly => assembly.GetName().Name).Should().Equal(SourcePackages.Names);
    }

    [Fact]
    [Trait("Req", "NFR-51")]
    public void EveryEvent_HasAnIdAndAName_AndNeitherIsUsedTwice_AcrossThePackages()
    {
        Events.Should().HaveCountGreaterThan(150, "the reader finds every package's events");
        Events.Where(e => e.Id <= 0 || string.IsNullOrWhiteSpace(e.Name)).Select(e => e.Method).Should().BeEmpty("every event has a stable id and name");
        Events.GroupBy(e => e.Id).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(", ", g.Select(e => e.Method))}")
            .Should().BeEmpty("an id names one event across every package");
        Events.GroupBy(e => e.Name).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(", ", g.Select(e => e.Method))}")
            .Should().BeEmpty("a name names one event across every package");
    }

    [Fact]
    [Trait("Req", "NFR-51")]
    public void EachPackage_LogsOnlyInItsOwnRange()
    {
        Events.Where(e => !_ranges.Any(r => r.Package == e.Package && e.Id >= r.First && e.Id <= r.Last))
            .Select(e => $"{e.Package} {e.Id} {e.Name}")
            .Should().BeEmpty("each package logs in its range, and a package with no range logs nothing");
        Events.Select(e => e.Package).Distinct().Should().BeEquivalentTo(_ranges.Select(r => r.Package), "Bellhop.Testing defines no event of its own");
    }

    [Fact]
    [Trait("Req", "NFR-51")]
    public void TheCatalogue_EscapesPipesAndJoinsLines_SoEachEventIsOneTableRow()
    {
        var catalogue = Catalogue([new Event("Bellhop", 1000, "Sample", "Warning", "One line.\nA | B\r\nThree.", "BellhopLog.Sample")]);

        catalogue.Should().Be("### Bellhop\n\n| Event id | Name | Level | Message |\n|---|---|---|---|\n| 1000 | Sample | Warning | One line. A \\| B Three. |");
    }

    [Fact]
    [Trait("Req", "NFR-51")]
    public void TheComparison_NamesTheEventsAddedRemovedChangedAndListedTwice()
    {
        var code = Catalogue([Sample(1000, "Kept"), Sample(1001, "Changed"), Sample(1002, "Added")]);
        var page = Catalogue([Sample(1000, "Kept"), Sample(1001, "Before"), Sample(1003, "Removed")]) + "\n| 1000 | Kept | Warning | Again. |";

        Difference(code, code).Should().BeNull();
        Difference(page, code).Should().Be(
            $"The event id catalogue on {_page} is not the code's. In the code but not on the page: [1002]; on the page but not in " +
            "the code: [1003]; changed: [1001]; listed more than once on the page: [1000].");
    }

    private static Event Sample(int id, string name) => new("Bellhop", id, name, "Warning", "Message.", name);

    /// <summary>How the page's catalogue differs from the code's, by event id; null when it is the same text.</summary>
    private static string? Difference(string published, string generated)
    {
        if (published == generated)
        {
            return null;
        }

        var code = Rows(generated, out _);
        var page = Rows(published, out var twice);
        var added = code.Keys.Except(page.Keys).Order().ToList();
        var removed = page.Keys.Except(code.Keys).Order().ToList();
        var changed = code.Keys.Intersect(page.Keys).Where(id => code[id] != page[id]).Order().ToList();
        return $"The event id catalogue on {_page} is not the code's. In the code but not on the page: [{string.Join(", ", added)}]; " +
            $"on the page but not in the code: [{string.Join(", ", removed)}]; changed: [{string.Join(", ", changed)}]" +
            (twice.Count > 0 ? $"; listed more than once on the page: [{string.Join(", ", twice)}]" : string.Empty) +
            (added.Count + removed.Count + changed.Count + twice.Count == 0 ? " (only the layout differs)" : string.Empty) + ".";
    }

    private static string Catalogue(IReadOnlyList<Event> events)
    {
        var text = new StringBuilder();
        foreach (var package in events.GroupBy(e => e.Package).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            if (text.Length > 0)
            {
                text.Append("\n\n");
            }

            text.Append(CultureInfo.InvariantCulture, $"### {package.Key}\n\n| Event id | Name | Level | Message |\n|---|---|---|---|");
            foreach (var e in package.OrderBy(e => e.Id))
            {
                var message = e.Message.Replace("\r\n", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Replace("|", "\\|", StringComparison.Ordinal);
                text.Append(CultureInfo.InvariantCulture, $"\n| {e.Id} | {e.Name} | {e.Level} | {message} |");
            }
        }

        return text.ToString();
    }

    private static string Section(string page)
    {
        var text = page.Replace("\r\n", "\n", StringComparison.Ordinal);
        var begin = text.IndexOf(_begin, StringComparison.Ordinal);
        var end = text.IndexOf(_end, StringComparison.Ordinal);
        begin.Should().BeGreaterThanOrEqualTo(0, $"{_page} marks where the catalogue begins with {_begin}");
        end.Should().BeGreaterThan(begin, $"{_page} marks where the catalogue ends with {_end}, after its beginning");
        return text[(begin + _begin.Length)..end].Trim('\n');
    }

    /// <summary>The catalogue's rows by event id, the first of each; <paramref name="twice"/> lists the ids with more than one.</summary>
    private static Dictionary<int, string> Rows(string catalogue, out List<int> twice)
    {
        var rows = new Dictionary<int, string>();
        twice = [];
        foreach (Match row in RowPattern().Matches(catalogue))
        {
            var id = int.Parse(row.Groups["id"].Value, CultureInfo.InvariantCulture);
            if (!rows.TryAdd(id, row.Value) && !twice.Contains(id))
            {
                twice.Add(id);
            }
        }

        twice.Sort();
        return rows;
    }

    private static (IReadOnlyList<Assembly>, IReadOnlyList<Event>) ReadEvents()
    {
        var assemblies = new List<Assembly>();
        var events = new List<Event>();
        foreach (var package in SourcePackages.Names)
        {
            var assembly = SourcePackages.Load(package, "events");
            assemblies.Add(assembly);
            foreach (var type in assembly.GetTypes())
            {
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (method.GetCustomAttribute<LoggerMessageAttribute>() is { } attribute)
                    {
                        events.Add(new Event(
                            package,
                            attribute.EventId,
                            attribute.EventName ?? string.Empty,
                            attribute.Level == LogLevel.None ? "set per call" : attribute.Level.ToString(),
                            attribute.Message,
                            $"{type.FullName}.{method.Name}"));
                    }
                }
            }
        }

        return (assemblies, events);
    }

    [GeneratedRegex(@"^\| (?<id>\d+) \|.*$", RegexOptions.Multiline)]
    private static partial Regex RowPattern();

    private sealed record Event(string Package, int Id, string Name, string Level, string Message, string Method);
}

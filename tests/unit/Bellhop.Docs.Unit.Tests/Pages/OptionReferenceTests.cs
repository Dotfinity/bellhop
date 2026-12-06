using System.Collections;
using System.Collections.ObjectModel;
using System.Globalization;
using Bellhop.Docs.Tests.TestSupport;
using Microsoft.Extensions.Logging;

namespace Bellhop.Docs.Tests.Pages;

/// <summary>
/// The option reference on docs/options.md is the code's: every option of every options type of the packages under
/// src/ has a row with the code's default and a statement of when to change it. The check itself is proved on pages in
/// memory, against the fixture types below, so the check of the real page cannot pass by finding nothing.
/// </summary>
public sealed class OptionReferenceTests
{
    private const string _page = "docs/options.md";

    private static readonly Type[] _types = [typeof(SampleOptions), typeof(OtherOptions)];

    // The line numbers the tests name are this page's. Its line endings are the checkout's, so they are made \n, as
    // the tests' expected lines are.
    private static readonly string _completePage = """
        # Option reference

        Prose before any section.

        ## Settings with no default

        A store's connection string has no default, so it is named in prose: `ConnectionString`.

        ## The sample: `SampleOptions`

        Package Bellhop.Docs.Unit.Tests.

        | Option | Default | When to change it |
        |---|---|---|
        | `Wait` | `00:00:05` (5 seconds) | When 5 s is too short \| or too long. |
        | `Name` | `null` | When one node needs a `name`. |
        | `Hosts` | `[]` | When the hosts are known. |

        ### Limits stay in the sample's section

        | Option | Default | When to change it |
        |:---|:---:|---:|
        | `Limit` | `65536` | When payloads are larger. |
        | `Share` | `0.8` | When memory is tighter. |
        | `Weights` | `{}` | When queues differ. |

        ```bash
        | `Wait` | broken |
        ```

        ## Other: `OtherOptions`

        | Option | Default | When to change it |
        |---|---|---|
        | `Enabled` | `true` | When the feature is not wanted. |
        | `Mode` | `Fast` | When fast is too fast. |

        """.ReplaceLineEndings("\n");

    private const string _waitRow = "| `Wait` | `00:00:05` (5 seconds) | When 5 s is too short \\| or too long. |\n";
    private const string _hostsRow = "| `Hosts` | `[]` | When the hosts are known. |\n";

    private static readonly Lazy<IReadOnlyList<Type>> _realTypes =
        new(() => OptionReference.Types(SourcePackages.Names.Select(package => SourcePackages.Load(package, "options types"))));

    private static IReadOnlyList<string> Check(string markdown) => OptionReference.Check("page.md", markdown, _types);

    // A page with lines after the last one of the complete page, whose first is line 37, in the section of OtherOptions.
    private static string With(string lines) => _completePage + lines;

    private static string Replacing(string old, string replacement)
    {
        _completePage.Should().Contain(old);
        return _completePage.Replace(old, replacement, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    [Trait("Req", "NFR-2")]
    public void ThePublishedReference_ListsEveryOptionOfEveryOptionsType_WithTheCodesDefaultAndWhenToChangeIt()
    {
        var markdown = Repository.ReadOrNull(_page);
        IReadOnlyList<string> problems = markdown is null
            ? [$"{_page} does not exist.", .. OptionReference.Check(_page, string.Empty, _realTypes.Value)]
            : OptionReference.Check(_page, markdown, _realTypes.Value);
        if (problems.Count == 0)
        {
            return;
        }

        var advice = string.Empty;
        var skeleton = OptionReference.Skeleton(markdown ?? string.Empty, _realTypes.Value);
        if (skeleton.Length > 0)
        {
            var output = Path.Combine(Repository.Root, "artifacts", "docs", "options.generated.md");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, skeleton);
            advice = $"\nThe missing sections and rows, with the code's defaults, are in {output}: paste them, and write each one's When to change it.";
        }

        Assert.Fail($"The option reference on {_page} is not the code's:\n{string.Join('\n', problems)}{advice}");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void TheOptionsTypes_AreThoseOfThePackagesUnderSrc_EachWithAUniqueName()
    {
        _realTypes.Value.Select(type => type.FullName).Should().Contain(
        [
            "Bellhop.BellhopOptions", "Bellhop.BellhopWorkerOptions", "Bellhop.EnqueueOptions", "Bellhop.Scheduling.RecurringJobOptions",
            "Bellhop.PostgreSql.PostgreSqlStoreOptions", "Bellhop.SqlServer.SqlServerStoreOptions", "Bellhop.Sqlite.SqliteStoreOptions",
            "Bellhop.Redis.RedisStoreOptions", "Bellhop.Redis.RedisNotificationOptions",
        ]);
        _realTypes.Value.Select(type => type.Assembly.GetName().Name).Should().OnlyContain(name => SourcePackages.Names.Contains(name));
        _realTypes.Value.Select(type => type.Name).Should().OnlyHaveUniqueItems("a section's heading names its type by its simple name");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void EveryOptionsType_CanBeCreated_AndEveryDefaultOfIt_CanBeShownOnThePage()
    {
        var problems = OptionReference.Check(_page, string.Empty, _realTypes.Value);

        problems.Should().HaveCount(_realTypes.Value.Count).And.OnlyContain(
            problem => problem.Contains(" has no section; ", StringComparison.Ordinal),
            "an empty page lacks only the sections: no type fails to be created and no default fails to be formatted");
        _realTypes.Value.Sum(type => OptionReference.Options(type).Count).Should().BeGreaterThan(40, "the options of every type are read");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void TheOptionsTypes_ArePublicConcreteNonGenericClassesNamedOptions()
    {
        var types = OptionReference.Types([typeof(OptionReferenceTests).Assembly]);

        types.Should().Contain([typeof(SampleOptions), typeof(OtherOptions), typeof(RecordOptions)]);
        types.Should().NotContain([typeof(AbstractOptions), typeof(StaticOptions), typeof(GenericOptions<>), typeof(HiddenOptions), typeof(OptionsHolder)]);
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void TheOptionsOfAType_AreItsPublicInstancePropertiesWithAPublicGetAndAPublicSetOrInit()
    {
        OptionReference.Options(typeof(SampleOptions)).Select(option => option.Name)
            .Should().Equal("Wait", "Name", "Hosts", "Limit", "Share", "Weights");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    [Trait("Req", "NFR-2")]
    public void ACompletePage_HasNoProblem_WithRowsUnderADeeperHeadingInTheirTypesSection()
    {
        Check(_completePage).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void APageWithWindowsLineEndings_IsReadTheSame()
    {
        Check(_completePage.Replace("\n", "\r\n", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void ARowInAFencedBlock_IsNotRead_ButTheSameRowOutsideOneIs()
    {
        Check(Replacing("```bash\n| `Wait` | broken |\n```\n", "| `Wait` | broken |\n"))
            .Should().Equal("page.md:27: the row has 2 cells, not 3 (Option, Default, When to change it); escape a | inside a cell as \\|.");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void ATypeWithNoSection_IsReported_NamingItsPackage()
    {
        Check(_completePage[.._completePage.IndexOf("## Other", StringComparison.Ordinal)]).Should().Equal(
            "page.md: OtherOptions (package Bellhop.Docs.Unit.Tests) has no section; add a level-2 heading that ends with `OtherOptions`, " +
            "and a row for each of its options.");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void ASectionNamingATypeThatIsNotAnOptionsType_IsReported_OnceForTheSection()
    {
        Check(With("## Gone: `GoneOptions`\n\n| `Wait` | `1` | Never. |\n")).Should().Equal(
            "page.md:37: the section's heading names `GoneOptions`, which is not an options type (SampleOptions, OtherOptions); " +
            "name one, or end the heading without a code span.");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void ATypeWithTwoSections_IsReported_AtTheSecond()
    {
        Check(With("## Again: `OtherOptions`\n"))
            .Should().Equal("page.md:37: a second section of OtherOptions (the first is on line 31); keep one.");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void AnOptionWithNoRow_IsReported_AtItsSection_WithTheRowToAdd()
    {
        Check(Replacing(_hostsRow, string.Empty)).Should().Equal(
            "page.md:9: SampleOptions.Hosts has no row in the section of SampleOptions; add | `Hosts` | `[]` | <when to change it> |.");
    }

    [Theory]
    [InlineData("Missing")]
    [InlineData("Computed")]
    [InlineData("Internal")]
    [InlineData("Shared")]
    [Trait("Req", "NFR-26")]
    public void ARowNamingNoOptionOfItsSectionsType_IsReported(string name)
    {
        Check(With($"| `{name}` | `1` | When it is not an option. |\n")).Should().Equal(
            $"page.md:37: the row names `{name}`, which is not an option of OtherOptions (a public instance property with a public get " +
            "and a public set or init); fix the name or remove the row.");
    }

    [Theory]
    [InlineData("`Enabled` (bool)")]
    [InlineData("`Enabled` `Mode`")]
    [InlineData("**`Enabled`**")]
    [Trait("Req", "NFR-26")]
    public void ARowWhoseOptionCellIsNotASingleCodeSpan_IsReported(string cell)
    {
        Check(With($"| {cell} | `true` | Again. |\n"))
            .Should().Equal($"page.md:37: the row's Option cell \"{cell}\" is not a single code span holding an option's name.");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void AnOptionWithTwoRows_IsReported_AtTheSecond()
    {
        Check(With("| `Enabled` | `true` | Again. |\n"))
            .Should().Equal("page.md:37: a second row for OtherOptions.Enabled (the first is on line 35); keep one.");
    }

    [Theory]
    [InlineData("Prose before any section.", 3, "(it is above every level-2 heading)")]
    [InlineData("A store's connection string has no default, so it is named in prose: `ConnectionString`.", 7, "(the heading on line 5 does not end with a code span)")]
    [Trait("Req", "NFR-26")]
    public void ARowInASectionOfNoType_IsReported(string line, int number, string where)
    {
        Check(Replacing(line, "| `Wait` | `00:00:05` | When it is too short. |"))
            .Should().Equal($"page.md:{number}: a table row in a section that names no options type {where}; move it to its type's section.");
    }

    [Theory]
    [InlineData("`00:00:06`", "00:00:06")]
    [InlineData("`0:00:05`", "0:00:05")]
    [InlineData("` 00:00:05 `", " 00:00:05 ")]
    [InlineData("`5 s`, which is `00:00:05`", "5 s")]
    [InlineData("``", "")]
    [Trait("Req", "NFR-26")]
    public void ADefaultCellWhoseFirstCodeSpanIsNotTheCodesDefault_IsReported_WithTheExpectedText(string cell, string shown)
    {
        Check(Replacing(_waitRow, $"| `Wait` | {cell} | When it is too short. |\n")).Should().Equal(
            $"page.md:15: the default of SampleOptions.Wait is `{shown}` on the page but `00:00:05` in the code; start its Default cell with `00:00:05`.");
    }

    [Theory]
    [InlineData("00:00:05")]
    [InlineData("5 seconds")]
    [InlineData("")]
    [Trait("Req", "NFR-26")]
    public void ADefaultCellWithNoCodeSpan_IsReported_WithTheExpectedText(string cell)
    {
        Check(Replacing(_waitRow, $"| `Wait` | {cell} | When it is too short. |\n")).Should().Equal(
            "page.md:15: the Default cell of SampleOptions.Wait has no code span; start it with `00:00:05`, the code's default.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-")]
    [InlineData("\u2013")]
    [InlineData("\u2014")]
    [Trait("Req", "NFR-26")]
    [Trait("Req", "NFR-2")]
    public void AnOptionWithAnEmptyStatementOfWhenToChangeIt_IsReported(string statement)
    {
        Check(Replacing("| `Name` | `null` | When one node needs a `name`. |", $"| `Name` | `null` | {statement} |")).Should().Equal(
            "page.md:16: SampleOptions.Name has no statement of when to change it; write one in its When to change it cell.");
    }

    [Theory]
    [InlineData("| `Enabled` | `true` | When a | is not escaped. |", 4)]
    [InlineData("| `Enabled` | `true` |", 2)]
    [InlineData("| `Enabled` | `true` | When. | |", 4)]
    [Trait("Req", "NFR-26")]
    public void ARowWithOtherThanThreeCells_IsReported(string row, int cells)
    {
        Check(With(row + "\n")).Should().Equal(
            $"page.md:37: the row has {cells} cells, not 3 (Option, Default, When to change it); escape a | inside a cell as \\|.");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void ADefaultTheCheckCannotFormat_IsReported_AskingForADecision()
    {
        OptionReference.Check("page.md", "## `UnformattableOptions`\n\n| `Id` | `?` | When the id is known. |\n", [typeof(UnformattableOptions)])
            .Should().Equal(
                "page.md: the default of UnformattableOptions.Id, 00000000-0000-0000-0000-000000000000 (Guid), is of a kind the check cannot format; " +
                "decide how the page shows it and teach OptionReference.TryFormat.");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void ATypeThatCannotBeCreatedWithNoArguments_IsReported()
    {
        OptionReference.Check("page.md", "## `UncreatableOptions`\n\n| `Size` | `1` | When it is too small. |\n", [typeof(UncreatableOptions)])
            .Should().ContainSingle().Which.Should().StartWith("page.md: UncreatableOptions cannot be created with no arguments, so its defaults cannot be read: ");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void TwoOptionsTypesWithOneName_AreReported()
    {
        OptionReference.Check("page.md", _completePage, [.. _types, typeof(Elsewhere.SampleOptions)]).Should().Equal(
            $"page.md: two options types are named SampleOptions ({typeof(SampleOptions).FullName}, {typeof(Elsewhere.SampleOptions).FullName}); " +
            "the page cannot tell their sections apart.");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void TheSkeleton_OfACompletePage_IsEmpty()
    {
        OptionReference.Skeleton(_completePage, _types).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void TheSkeleton_HoldsTheMissingSectionsAndRows_WithTheCodesDefaultsAndEmptyStatements()
    {
        var page = Replacing(_hostsRow, string.Empty);
        page = page[..page.IndexOf("## Other", StringComparison.Ordinal)];

        OptionReference.Skeleton(page, _types).Should().Be(
            "## `SampleOptions`\n\n<!-- the rows missing from the section of SampleOptions on line 9 -->\n\n" +
            "| Option | Default | When to change it |\n|---|---|---|\n| `Hosts` | `[]` |  |\n" +
            "\n## `OtherOptions`\n\nPackage Bellhop.Docs.Unit.Tests.\n\n" +
            "| Option | Default | When to change it |\n|---|---|---|\n| `Enabled` | `true` |  |\n| `Mode` | `Fast` |  |\n");
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    [Trait("Req", "NFR-2")]
    public void APastedSkeleton_LacksOnlyTheStatementsOfWhenToChangeIt()
    {
        var page = _completePage[.._completePage.IndexOf("## Other", StringComparison.Ordinal)];

        Check(page + OptionReference.Skeleton(page, _types)).Should().Equal(
            "page.md:37: OtherOptions.Enabled has no statement of when to change it; write one in its When to change it cell.",
            "page.md:38: OtherOptions.Mode has no statement of when to change it; write one in its When to change it cell.");
    }

    [Theory]
    [MemberData(nameof(Formats))]
    [Trait("Req", "NFR-26")]
    public void TheDefault_IsFormattedAsThePageShowsIt(object? value, string expected)
    {
        OptionReference.TryFormat(value, out var text).Should().BeTrue();
        text.Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "NFR-26")]
    public void ANumber_IsFormattedInTheInvariantCulture_WhateverTheCurrentOne()
    {
        var current = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            OptionReference.TryFormat(0.8, out var share).Should().BeTrue();
            OptionReference.TryFormat(1234567.5m, out var amount).Should().BeTrue();
            OptionReference.TryFormat(TimeSpan.FromMilliseconds(1500), out var span).Should().BeTrue();

            share.Should().Be("0.8");
            amount.Should().Be("1234567.5");
            span.Should().Be("00:00:01.5000000");
        }
        finally
        {
            CultureInfo.CurrentCulture = current;
        }
    }

    [Theory]
    [MemberData(nameof(Unformattable))]
    [Trait("Req", "NFR-26")]
    public void ADefaultOfAnotherKind_CannotBeFormatted(object value)
    {
        OptionReference.TryFormat(value, out var text).Should().BeFalse();
        text.Should().BeNull();
    }

    public static TheoryData<object?, string> Formats => new()
    {
        { null, "null" },
        { "default", "default" },
        { "", "\"\"" },
        { true, "true" },
        { false, "false" },
        { TimeSpan.FromSeconds(1), "00:00:01" },
        { TimeSpan.FromMinutes(1), "00:01:00" },
        { TimeSpan.FromDays(7), "7.00:00:00" },
        { TimeSpan.Zero, "00:00:00" },
        { 65536, "65536" },
        { 65536L, "65536" },
        { -1, "-1" },
        { (byte)3, "3" },
        { 0.8, "0.8" },
        { 0.8f, "0.8" },
        { 2.5m, "2.5" },
        { LogLevel.Information, "Information" },
        { SampleMode.Slow, "Slow" },
        { Array.Empty<string>(), "[]" },
        { new List<TimeSpan>(), "[]" },
        { new Dictionary<string, int>(), "{}" },
        { ReadOnlyDictionary<string, int>.Empty, "{}" },
        { new Hashtable(), "{}" },
    };

    public static TheoryData<object> Unformattable => new()
    {
        { new List<string> { "a" } },
        { new Dictionary<string, int> { ["a"] = 1 } },
        { DateTimeOffset.UnixEpoch },
        { Guid.Empty },
        { 'c' },
        { new object() },
        { (SampleMode)7 },
        { new Uri("https://example.com/") },
    };

    public enum SampleMode
    {
        Slow,
        Fast,
    }

    public sealed class SampleOptions
    {
        public TimeSpan Wait { get; set; } = TimeSpan.FromSeconds(5);

        public string? Name { get; init; }

        public IReadOnlyList<string> Hosts { get; set; } = [];

        public long Limit { get; set; } = 65536;

        public double Share { get; set; } = 0.8;

        public IReadOnlyDictionary<string, int> Weights { get; set; } = new Dictionary<string, int>();

        public string Computed { get; } = "not an option: it cannot be set";

        public string Internal { get; internal set; } = "not an option: only Bellhop can set it";

        public static string Shared { get; set; } = "not an option: it is not the instance's";
    }

    public sealed class OtherOptions
    {
        public bool Enabled { get; set; } = true;

        public SampleMode Mode { get; set; } = SampleMode.Fast;
    }

    public sealed record RecordOptions(int Size)
    {
        public RecordOptions()
            : this(1)
        {
        }
    }

    public abstract class AbstractOptions
    {
        public int Size { get; set; }
    }

    public static class StaticOptions
    {
        public const int Size = 1;
    }

    public sealed class GenericOptions<T>
    {
        public T? Value { get; set; }
    }

    public sealed class OptionsHolder
    {
        public int Size { get; set; }
    }

    public sealed class UnformattableOptions
    {
        public Guid Id { get; set; } = Guid.Empty;
    }

    public sealed class UncreatableOptions(int size)
    {
        public int Size { get; set; } = size;
    }

    internal sealed class HiddenOptions
    {
        public int Size { get; set; }
    }

    public static class Elsewhere
    {
        public sealed class SampleOptions
        {
            public int Size { get; set; }
        }
    }
}

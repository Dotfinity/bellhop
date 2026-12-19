using Bellhop.Docs.Tests.TestSupport;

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
    private const string _nameRow = "| `Name` | `null` | When one node needs a `name`. |";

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

    [Theory]
    [Trait("Req", "NFR-26")]
    [Trait("Req", "NFR-2")]
    [InlineData("a type with no section", "OtherOptions (package Bellhop.Docs.Unit.Tests) has no section")]
    [InlineData("a section naming no options type", "page.md:37: the section's heading names `GoneOptions`")]
    [InlineData("a second section of a type", "page.md:37: a second section of OtherOptions")]
    [InlineData("an option with no row", "page.md:9: SampleOptions.Hosts has no row")]
    [InlineData("a row naming no option", "page.md:37: the row names `Missing`")]
    [InlineData("a second row of an option", "page.md:37: a second row for OtherOptions.Enabled")]
    [InlineData("a default other than the code's", "page.md:15: the default of SampleOptions.Wait is `00:00:06`")]
    [InlineData("a default with no code span", "page.md:15: the Default cell of SampleOptions.Wait has no code span")]
    [InlineData("an empty statement of when to change it", "page.md:16: SampleOptions.Name has no statement")]
    [InlineData("a dash for a statement of when to change it", "page.md:16: SampleOptions.Name has no statement")]
    [InlineData("a default the check cannot format", "the default of UnformattableOptions.Id")]
    [InlineData("a type that cannot be created", "UncreatableOptions cannot be created with no arguments")]
    public void EachKindOfProblem_IsReported(string problem, string expected) =>
        Problems(problem).Should().ContainSingle(problem).Which.Should().Contain(expected);

    // Non-empty collections have no form the page shows; formatted as [] or {} they would pass a page that says empty.
    [Fact]
    [Trait("Req", "NFR-26")]
    public void ANonEmptyCollectionDefault_CannotBeFormatted()
    {
        OptionReference.TryFormat(new List<string> { "a" }, out _).Should().BeFalse();
        OptionReference.TryFormat(new Dictionary<string, int> { ["a"] = 1 }, out _).Should().BeFalse();
    }

    private static IReadOnlyList<string> Problems(string problem) => problem switch
    {
        "a type with no section" => Check(_completePage[.._completePage.IndexOf("## Other", StringComparison.Ordinal)]),
        "a section naming no options type" => Check(With("## Gone: `GoneOptions`\n\n| `Wait` | `1` | Never. |\n")),
        "a second section of a type" => Check(With("## Again: `OtherOptions`\n")),
        "an option with no row" => Check(Replacing(_hostsRow, string.Empty)),
        "a row naming no option" => Check(With("| `Missing` | `1` | When it is not an option. |\n")),
        "a second row of an option" => Check(With("| `Enabled` | `true` | Again. |\n")),
        "a default other than the code's" => Check(Replacing(_waitRow, "| `Wait` | `00:00:06` | When it is too short. |\n")),
        "a default with no code span" => Check(Replacing(_waitRow, "| `Wait` | 5 seconds | When it is too short. |\n")),
        "an empty statement of when to change it" => Check(Replacing(_nameRow, "| `Name` | `null` |  |")),
        "a dash for a statement of when to change it" => Check(Replacing(_nameRow, "| `Name` | `null` | - |")),
        "a default the check cannot format" =>
            OptionReference.Check("page.md", "## `UnformattableOptions`\n\n| `Id` | `?` | When the id is known. |\n", [typeof(UnformattableOptions)]),
        "a type that cannot be created" =>
            OptionReference.Check("page.md", "## `UncreatableOptions`\n\n| `Size` | `1` | When it is too small. |\n", [typeof(UncreatableOptions)]),
        _ => throw new ArgumentOutOfRangeException(nameof(problem), problem, null),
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
}

using System.Reflection;
using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Docs.Tests.ReleaseChecks;

/// <summary>
/// Option names as configuration keys: within a major version, every key the release baseline's option reference gives
/// is still on the build's, so a configuration file written for the baseline binds the same options. The rule is proved
/// on pages in memory, and the real check asserts it read the baseline's keys, so it cannot pass by reading nothing.
/// </summary>
public sealed class OptionKeysTests
{
    private const string _optionsPage = "docs/options.md";

    private static readonly string _page = """
        # Option reference

        ## Setting options

        The node's options are read from the `Bellhop` configuration section.

        | Option | Default | When to change it |
        |---|---|---|
        | `NotAnOption` | `x` | A row outside every type's section. |

        ## The node: `BellhopOptions`

        Package Bellhop, read from the `Bellhop` configuration section.

        | Option | Default | When to change it |
        |---|---|---|
        | `PollInterval` | `00:00:01` | Rarely. |
        | `LeaseDuration` | `00:01:00` | In tests. |

        ## The worker: `BellhopWorkerOptions`

        Package Bellhop, read from the `Bellhop:Worker` configuration section and set in `AddWorker`.

        | Option | Default | When to change it |
        |---|---|---|
        | `Queues` | `[]` | When jobs use other queues. |

        ## Per call: `EnqueueOptions`

        Package Bellhop. Given with one call.

        | Option | Default | When to change it |
        |---|---|---|
        | `Queue` | `null` | When one job goes elsewhere. |
        """.ReplaceLineEndings("\n");

    private static string Replacing(string old, string replacement)
    {
        _page.Should().Contain(old);
        return _page.Replace(old, replacement, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    public void TheBuildsOptionReference_KeepsEveryConfigurationKeyOfTheReleaseBaselines()
    {
        var baseline = ReleaseBaseline.Current;
        if (!baseline.SameMajor)
        {
            Assert.Skip(
                $"This build ({baseline.BuildVersion}) is a new major version after the baseline {baseline.Version}: options may be renamed, " +
                "and the major's breaking-change list in docs/upgrading/ is required instead.");
        }

        IReadOnlyList<(string Key, string Option)> before = [.. OptionKeys.Of(baseline.ReadFile(_optionsPage)), .. KeyedSections.Of(baseline.ReadFile)];
        IReadOnlyList<(string Key, string Option)> after = [.. OptionKeys.Of(Repository.Read(_optionsPage)), .. KeyedSections.Of(Repository.Read)];

        before.Select(key => key.Key).Should().Contain(
            ["Bellhop:PollInterval", "Bellhop:Worker:Queues", "Bellhop:Dashboard:BasicAuth:MaxFailedLogins", "EnqueueOptions.Queue", "PostgreSqlStoreOptions.Schema",
                "Bellhop:RecurringJobs:<name>:Schedule", "Bellhop:Notifications:Rules:<name>:Trigger", "Bellhop:Notifications:Channels:<name>:Url"],
            "the check reads the keys of the baseline's page and keyed sections ({0})", baseline.Reference);
        OptionKeys.Violations(before, after).Should().BeEmpty(
            "within a major version every option of {0} ({1}) keeps its configuration key", baseline.Reference, baseline.Version);
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    public void TheOptionReferencesConfigurationSections_AreTheOnesTheCodeBinds()
    {
        var types = OptionReference.Types(SourcePackages.Names.Select(package => SourcePackages.Load(package, "options types")));

        types.Where(type => OptionKeys.SectionName(type) is not null).Select(type => type.Name).Should().Contain(
            ["BellhopOptions", "BellhopWorkerOptions", "DashboardBasicAuthOptions"], "the check compares the sections the code binds");
        OptionKeys.SectionViolations(_optionsPage, Repository.Read(_optionsPage), types).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    public void TheKeyedSectionsReadFromSource_AreTheOnesTheBuildsCodeReads()
    {
        var core = typeof(BellhopOptions).Assembly;
        foreach (var (sectionFile, readerFile) in KeyedSections.Sources)
        {
            var section = core.GetType(TypeName(sectionFile), throwOnError: true)!.GetField("SectionPath", BindingFlags.Public | BindingFlags.Static)!.GetRawConstantValue();
            var keys = (IEnumerable<string>)core.GetType(TypeName(readerFile), throwOnError: true)!.GetField("_keys", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

            KeyedSections.SectionPath(sectionFile, Repository.Read(sectionFile)).Should().Be((string?)section, "the source of {0} is what the code reads", sectionFile);
            KeyedSections.SettingKeys(readerFile, Repository.Read(readerFile)).Should().Equal(keys, "the source of {0} is what the code reads", readerFile);
        }

        // Namespaces follow folders, and src/Bellhop's root namespace is Bellhop.
        static string TypeName(string file) => file["src/".Length..^".cs".Length].Replace('/', '.');
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    public void TheKeys_AreTheConfigurationSectionsPaths_OrTheTypesNameForATypeSetInCode()
    {
        OptionKeys.Of(_page).Should().Equal(
            ("Bellhop:PollInterval", "BellhopOptions.PollInterval"),
            ("Bellhop:LeaseDuration", "BellhopOptions.LeaseDuration"),
            ("Bellhop:Worker:Queues", "BellhopWorkerOptions.Queues"),
            ("EnqueueOptions.Queue", "EnqueueOptions.Queue"));
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    [InlineData("the same page", "# Option reference", "# Option reference")]
    [InlineData("an added option", "| `Queues` | `[]` | When jobs use other queues. |", "| `Queues` | `[]` | When jobs use other queues. |\n| `Concurrency` | `null` | When jobs wait on I/O. |")]
    [InlineData("an added options type", "## Per call: `EnqueueOptions`", "## Redis: `RedisStoreOptions`\n\n| Option | Default | When to change it |\n|---|---|---|\n| `KeyPrefix` | `bellhop:` | When two applications share Redis. |\n\n## Per call: `EnqueueOptions`")]
    [InlineData("a configuration key in another case, which configuration binds alike", "| `PollInterval` |", "| `pollInterval` |")]
    [InlineData("rows reordered", "| `PollInterval` | `00:00:01` | Rarely. |\n| `LeaseDuration` | `00:01:00` | In tests. |", "| `LeaseDuration` | `00:01:00` | In tests. |\n| `PollInterval` | `00:00:01` | Rarely. |")]
    [InlineData("a section heading reworded", "## The node: `BellhopOptions`", "## Node: `BellhopOptions`")]
    public void ABuildThatKeepsEveryKey_IsAccepted(string what, string old, string replacement) =>
        OptionKeys.Violations(_page, Replacing(old, replacement)).Should().BeEmpty("{0} keeps every key", what);

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    [InlineData("a renamed option", "| `PollInterval` |", "| `PollingInterval` |", "Bellhop:PollInterval (BellhopOptions.PollInterval in the baseline)")]
    [InlineData("a removed option", "| `LeaseDuration` | `00:01:00` | In tests. |\n", "", "Bellhop:LeaseDuration (BellhopOptions.LeaseDuration in the baseline)")]
    [InlineData("a renamed option of a type set in code", "| `Queue` |", "| `QueueName` |", "EnqueueOptions.Queue (EnqueueOptions.Queue in the baseline)")]
    [InlineData("a type moved to another configuration section", "read from the `Bellhop:Worker` configuration section", "read from the `Bellhop:Workers` configuration section", "Bellhop:Worker:Queues (BellhopWorkerOptions.Queues in the baseline)")]
    [InlineData("a type no longer read from configuration", "read from the `Bellhop:Worker` configuration section and set", "set", "Bellhop:Worker:Queues (BellhopWorkerOptions.Queues in the baseline)")]
    [InlineData("a renamed type set in code", "## Per call: `EnqueueOptions`", "## Per call: `CallOptions`", "EnqueueOptions.Queue (EnqueueOptions.Queue in the baseline)")]
    public void ABuildThatLosesAKey_IsRefused_NamingTheKey(string what, string old, string replacement, string key) =>
        OptionKeys.Violations(_page, Replacing(old, replacement)).Should().ContainSingle(what)
            .Which.Should().Be($"renamed or removed option: {key} is not in the build.");

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    public void ARemovedTypeSection_IsRefused_OnceForEachOfItsKeys()
    {
        var build = Replacing("## The node: `BellhopOptions`", "## The node, no longer an options type");

        OptionKeys.Violations(_page, build).Should().Equal(
            "renamed or removed option: Bellhop:PollInterval (BellhopOptions.PollInterval in the baseline) is not in the build.",
            "renamed or removed option: Bellhop:LeaseDuration (BellhopOptions.LeaseDuration in the baseline) is not in the build.");
    }
    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    [InlineData("the sections the code binds", "", "")]
    [InlineData("a section renamed in the code", "Bellhop:Worker", "the section of BellhopWorkerOptions says it is read from the `Bellhop:Worker` configuration section, but its code binds Bellhop:Workers (BellhopWorkerOptions.SectionName).")]
    [InlineData("a type the code binds that the page sets in code", "EnqueueOptions", "the section of EnqueueOptions says it is read from the `Bellhop:Enqueue` configuration section, but its code binds none (EnqueueOptions has no SectionName); say how it is set instead.")]
    [InlineData("a section the code binds that the page leaves out", "Bellhop", "the code binds BellhopOptions from the Bellhop configuration section (BellhopOptions.SectionName), but its section names none; write \"read from the `Bellhop` configuration section\" in it.")]
    public void APagesConfigurationSection_OtherThanTheOneTheCodeBinds_IsReported(string what, string changed, string expected)
    {
        var page = changed switch
        {
            "Bellhop:Worker" => _page,
            "EnqueueOptions" => Replacing("Package Bellhop. Given with one call.", "Package Bellhop, read from the `Bellhop:Enqueue` configuration section."),
            "Bellhop" => Replacing("Package Bellhop, read from the `Bellhop` configuration section.", "Package Bellhop."),
            _ => _page,
        };
        Type[] types = changed == "Bellhop:Worker"
            ? [typeof(BellhopOptions), typeof(RenamedWorker.BellhopWorkerOptions), typeof(EnqueueOptions)]
            : [typeof(BellhopOptions), typeof(BellhopWorkerOptions), typeof(EnqueueOptions)];

        var violations = OptionKeys.SectionViolations("page.md", page, types);

        if (expected.Length == 0)
        {
            violations.Should().BeEmpty("{0} are the page's", what);
        }
        else
        {
            violations.Should().ContainSingle(what).Which.Should().EndWith(expected);
        }
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    public void AKeyedSectionsKeys_AreReadFromItsSectionPathAndItsReadersKeys()
    {
        KeyedSections.SectionPath("s.cs", _recurringSection).Should().Be("Bellhop:RecurringJobs");
        KeyedSections.SettingKeys("r.cs", _recurringReader).Should().Equal("Job", "Schedule", "TimeZone", "Payload");
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    [InlineData("a renamed section", "Bellhop:RecurringJobs\";", "Bellhop:Recurring\";", "Bellhop:RecurringJobs:<name>:Job", 4)]
    [InlineData("a renamed setting const", "JobKey = \"Job\"", "JobKey = \"JobName\"", "Bellhop:RecurringJobs:<name>:Job", 1)]
    [InlineData("a removed setting", "        nameof(RecurringJobOptions.TimeZone),\n", "", "Bellhop:RecurringJobs:<name>:TimeZone", 1)]
    public void AKeyedSectionsRenamedOrRemovedKey_IsReported(string what, string old, string replacement, string key, int count)
    {
        var baseline = KeyedKeys(_recurringSection, _recurringReader);
        var build = old.Contains("RecurringJobs", StringComparison.Ordinal)
            ? KeyedKeys(_recurringSection.Replace(old, replacement, StringComparison.Ordinal), _recurringReader)
            : KeyedKeys(_recurringSection, _recurringReader.Replace(old, replacement, StringComparison.Ordinal));

        var violations = OptionKeys.Violations(baseline, build);

        violations.Should().HaveCount(count, what).And.Contain(v => v.Contains(key + " (", StringComparison.Ordinal));
        OptionKeys.Violations(baseline, KeyedKeys(_recurringSection, _recurringReader.Replace("        PayloadKey,\n", "        PayloadKey,\n        \"Tags\",\n", StringComparison.Ordinal)))
            .Should().BeEmpty("an added setting keeps every key");
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    [InlineData("private const string SectionPath = \"x\";\nprivate const string SectionPath = \"y\";", "Keys = [ \"A\" ];")]
    [InlineData("public const string SectionPath = \"Bellhop:X\";", "Keys = [ Unknown ];")]
    [InlineData("public const string SectionPath = \"Bellhop:X\";", "Keys = [ \"A\" /* a comment */ ];")]
    [InlineData("public const string SectionPath = \"Bellhop:X\";", "ImmutableArray<string> Settings = [ \"A\" ];")]
    public void ASourceOfAnUnknownShape_FailsTheReading(string section, string reader)
    {
        var read = () => KeyedSections.SectionPath("s.cs", section) + string.Join(",", KeyedSections.SettingKeys("r.cs", reader));

        read.Should().Throw<InvalidDataException>();
    }

    private static readonly string _recurringSection = """
        internal sealed class RecurringJobsConfiguration : KeyedConfiguration
        {
            public const string SectionPath = "Bellhop:RecurringJobs";
        }
        """.ReplaceLineEndings("\n");

    private static readonly string _recurringReader = """
        internal static class ConfiguredRecurringJobReader
        {
            public const string JobKey = "Job";
            public const string PayloadKey = "Payload";

            private static readonly ImmutableArray<string> Keys =
            [
                JobKey,
                "Schedule",
                nameof(RecurringJobOptions.TimeZone),
                PayloadKey,
            ];
        }
        """.ReplaceLineEndings("\n");

    /// <summary>The worker's options type as a build that renamed its section would have it.</summary>
    public static class RenamedWorker
    {
        public sealed class BellhopWorkerOptions
        {
            public const string SectionName = "Bellhop:Workers";
        }
    }

    private static IReadOnlyList<(string Key, string Option)> KeyedKeys(string section, string reader) =>
        [.. KeyedSections.SettingKeys("r.cs", reader).Select(setting => ($"{KeyedSections.SectionPath("s.cs", section)}:{KeyedSections.Entry}:{setting}", setting))];
}

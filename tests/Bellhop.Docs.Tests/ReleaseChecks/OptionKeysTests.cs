using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Packaging.Tests;

namespace Bellhop.Docs.Tests.ReleaseChecks;

/// <summary>
/// Option names as configuration keys: within a major version, every key the release baseline's option reference gives
/// is still on the build's, so a configuration file written for the baseline binds the same options. The rule is proved
/// on pages in memory, and the real check asserts it read the baseline's keys, so it cannot pass by reading nothing.
/// </summary>
public sealed class OptionKeysTests
{
    private const string OptionsPage = "docs/options.md";

    private static readonly string Page = """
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
        Page.Should().Contain(old);
        return Page.Replace(old, replacement, StringComparison.Ordinal);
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

        var before = baseline.ReadFile(OptionsPage);
        var after = Repository.Read(OptionsPage);

        OptionKeys.Of(before).Select(key => key.Key).Should().Contain(
            ["Bellhop:PollInterval", "Bellhop:Worker:Queues", "Bellhop:Dashboard:BasicAuth:MaxFailedLogins", "EnqueueOptions.Queue", "PostgreSqlStoreOptions.Schema"],
            "the check reads the keys of the baseline's page ({0})", baseline.Reference);
        OptionKeys.Violations(before, after).Should().BeEmpty(
            "within a major version every option of {0} ({1}) keeps its configuration key", baseline.Reference, baseline.Version);
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    public void TheKeys_AreTheConfigurationSectionsPaths_OrTheTypesNameForATypeSetInCode()
    {
        OptionKeys.Of(Page).Should().Equal(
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
        OptionKeys.Violations(Page, Replacing(old, replacement)).Should().BeEmpty("{0} keeps every key", what);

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
        OptionKeys.Violations(Page, Replacing(old, replacement)).Should().ContainSingle(what)
            .Which.Should().Be($"renamed or removed option: {key} is not on the build's option reference.");

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-10")]
    public void ARemovedTypeSection_IsRefused_OnceForEachOfItsKeys()
    {
        var build = Replacing("## The node: `BellhopOptions`", "## The node, no longer an options type");

        OptionKeys.Violations(Page, build).Should().Equal(
            "renamed or removed option: Bellhop:PollInterval (BellhopOptions.PollInterval in the baseline) is not on the build's option reference.",
            "renamed or removed option: Bellhop:LeaseDuration (BellhopOptions.LeaseDuration in the baseline) is not on the build's option reference.");
    }
}

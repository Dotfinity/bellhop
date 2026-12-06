using System.Globalization;
using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Redis.Tests.Keys;

/// <summary>
/// The release gate's check of the Redis store's layout: the build's docs/redis-key-layout.md keeps every key pattern
/// with its type, every job-hash field and every channel of the release baseline's, and a raised layout version comes
/// with its migration; deliberately breaking changes to the build's document are each reported by name, and the rule is
/// checked on small literal documents. It reads documents only, so it needs no Redis server.
/// </summary>
public sealed class KeyLayoutCompatibilityTests
{
    private const string _documentPath = "docs/redis-key-layout.md";

    private static string BuildText => File.ReadAllText(RepositoryFiles.KeyLayoutDocument).ReplaceLineEndings("\n");

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-56")]
    public void TheBuildsLayout_AgainstTheBaselines_OnlyAddsKeysFieldsAndChannels()
    {
        var baseline = SameMajorBaseline();
        var before = KeyLayout.Parse(baseline.ReadFile(_documentPath));

        var violations = KeyLayoutCompatibility.Violations(before, KeyLayout.Document);

        before.Patterns.Should().Contain(p => p.Pattern == "<prefix>{_shared}{<namespace>}:job:<id>", "the baseline's key table is read");
        before.JobHashFields.Should().Contain(["seq", "priority", "p:<key>"], "the baseline's job-hash table is read");
        before.Channels.Should().Contain("<prefix>{_shared}:controls", "the baseline's channel tables are read");
        before.MigrationVersions.Should().Contain(before.Version, "the baseline's migration table is read");
        violations.Should().BeEmpty(
            "within a major version the build only adds to the Redis key layout of {0} ({1})", baseline.Reference, baseline.Version);
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-56")]
    [InlineData("a removed key pattern")]
    [InlineData("a changed key type")]
    [InlineData("a removed job-hash field")]
    [InlineData("a field removed from a row of several")]
    [InlineData("a removed channel")]
    [InlineData("a lower layout version")]
    [InlineData("a higher layout version without its migration")]
    public void ABreakingChange_ToTheBuildsDocument_IsReported(string what)
    {
        var text = BuildText;

        var (changed, expected) = Break(text, what);

        changed.Should().NotBe(text, "the fixture changed the document");
        KeyLayoutCompatibility.Violations(KeyLayout.Parse(text), KeyLayout.Parse(changed)).Should().ContainSingle(what).Which.Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-56")]
    [InlineData("a higher layout version with its migration")]
    [InlineData("an added key pattern")]
    [InlineData("an added job-hash field")]
    [InlineData("an added channel")]
    [InlineData("rewritten prose")]
    public void ACompatibleChange_ToTheBuildsDocument_IsNotReported(string what)
    {
        var text = BuildText;

        var changed = Widen(text, what);

        changed.Should().NotBe(text, "the fixture changed the document");
        KeyLayoutCompatibility.Violations(KeyLayout.Parse(text), KeyLayout.Parse(changed)).Should().BeEmpty(what);
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-56")]
    [InlineData("a key removed", "removes key <prefix>{_shared}:b")]
    [InlineData("a key renamed", "removes key <prefix>{_shared}:a")]
    [InlineData("a key's type changed", "changes the type of key <prefix>{_shared}:a from hash to string")]
    [InlineData("a field removed", "removes job-hash field queue")]
    [InlineData("a channel removed", "removes channel <prefix>{_shared}:wake")]
    [InlineData("the version lowered", "lowers the layout version from 2 to 1")]
    [InlineData("the version raised without its migration", "raises the layout version to 3 without a row for version 3 under Migrating by hand")]
    [InlineData("a key added", null)]
    [InlineData("a field added", null)]
    [InlineData("a channel added", null)]
    [InlineData("a channel moved to the other table", null)]
    [InlineData("the version raised with every migration", null)]
    [InlineData("the prose rewritten", null)]
    public void TheRule_OnLiteralDocuments(string change, string? expected)
    {
        var before = KeyLayout.Parse(Document());

        var after = KeyLayout.Parse(Change(change));

        var violations = KeyLayoutCompatibility.Violations(before, after);
        if (expected is null)
        {
            violations.Should().BeEmpty(change);
        }
        else
        {
            violations.Should().ContainSingle(change).Which.Should().Be(expected);
        }
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-56")]
    public void TheDocument_IsReadForEveryNameInBackticks_EachChannelOnce_AndEveryMigrationRow()
    {
        var layout = KeyLayout.Parse(Document());

        layout.JobHashFields.Should().Equal("seq", "name", "queue", "p:<key>");
        layout.Channels.Should().Equal("<prefix>{_shared}{<namespace>}:wake", "<prefix>{_shared}:wake", "<prefix>{_shared}:controls");
        layout.MigrationVersions.Should().Equal(1, 2);
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-56")]
    public void ADocumentWithoutTheOtherTables_HasNoneOfTheirRows_AndARowThatCannotBeRead_IsRefused()
    {
        var keysOnly = KeyLayout.Parse("**Layout version 1**\n\n| Pattern | Type | Score or value | Written by |\n|---|---|---|---|\n| `<prefix>{_shared}:a` | set | x | y |\n");

        keysOnly.JobHashFields.Should().BeEmpty();
        keysOnly.Channels.Should().BeEmpty();
        keysOnly.MigrationVersions.Should().BeEmpty();
        FluentActions.Invoking(() => KeyLayout.Parse(Document().Replace("| `seq` |", "| seq |", StringComparison.Ordinal)))
            .Should().Throw<InvalidDataException>().WithMessage("*seq*backticks*");
        FluentActions.Invoking(() => KeyLayout.Parse(Document().Replace("| 2 | layout 2 |", "| two | layout 2 |", StringComparison.Ordinal)))
            .Should().Throw<InvalidDataException>().WithMessage("*two*layout version*");
    }

    private static ReleaseBaseline SameMajorBaseline()
    {
        var baseline = ReleaseBaseline.Current;
        if (!baseline.SameMajor)
        {
            Assert.Skip(
                $"This build ({baseline.BuildVersion}) is a new major version after the baseline {baseline.Version}: breaking key-layout changes are allowed, " +
                "and the major's breaking-change list in docs/upgrading/ is required instead.");
        }

        return baseline;
    }

    private static (string Changed, string Expected) Break(string text, string what)
    {
        const string Retry = "<prefix>{_shared}{<namespace>}:retry";
        const string QueueWake = "<prefix>{_shared}{<namespace>}:queue:<queue>:wake";
        var version = KeyLayout.Parse(text).Version;
        return what switch
        {
            "a removed key pattern" => (RemoveRows(text, $"| `{Retry}` |"), $"removes key {Retry}"),
            "a changed key type" => (Replace(text, $"| `{Retry}` | sorted set |", $"| `{Retry}` | hash |"), $"changes the type of key {Retry} from sorted set to hash"),
            "a removed job-hash field" => (RemoveRows(text, "| `cancel` |"), "removes job-hash field cancel"),
            "a field removed from a row of several" => (Replace(text, "| `name`, `queue`, `priority`, `payload` |", "| `name`, `queue`, `payload` |"), "removes job-hash field priority"),
            "a removed channel" => (RemoveRows(text, $"| `{QueueWake}` |"), $"removes channel {QueueWake}"),
            "a lower layout version" => (WithVersion(text, version - 1), $"lowers the layout version from {version} to {version - 1}"),
            "a higher layout version without its migration" =>
                (WithVersion(text, version + 1), $"raises the layout version to {version + 1} without a row for version {version + 1} under Migrating by hand"),
            _ => throw new ArgumentOutOfRangeException(nameof(what), what, "No such breaking change."),
        };
    }

    private static string Widen(string text, string what)
    {
        var version = KeyLayout.Parse(text).Version;
        return what switch
        {
            "a higher layout version with its migration" => AddRowAfter(
                WithVersion(text, version + 1),
                $"| {version} |",
                $"| {version + 1} | a fixture's migration | `HSET bellhop:{{_shared}}:store layout {version + 1}` |"),
            "an added key pattern" => AddRowAfter(text, "| `<prefix>{_shared}:store` |", "| `<prefix>{_shared}:fixture` | set | a fixture's key | nothing |"),
            "an added job-hash field" => AddRowAfter(text, "| `cancel` |", "| `fixture` | a fixture's field |"),
            "an added channel" => AddRowAfter(text, "| `<prefix>{_shared}:controls` |", "| `<prefix>{_shared}:fixture` | a fixture's channel |"),
            "rewritten prose" => AddRowAfter(
                RemoveRows(text, "| `<prefix>{_shared}:store` |"),
                "| `<prefix>{_shared}:migration-lock` |",
                "| `<prefix>{_shared}:store` | hash | rewritten | rewritten |"),
            _ => throw new ArgumentOutOfRangeException(nameof(what), what, "No such compatible change."),
        };
    }

    private static string Change(string change) => change switch
    {
        "a key removed" => Document(keys: "| `<prefix>{_shared}:a` | hash | x | y |"),
        "a key renamed" => Document(keys: "| `<prefix>{_shared}:a2` | hash | x | y |\n| `<prefix>{_shared}:b` | set | x | y |"),
        "a key's type changed" => Document(keys: "| `<prefix>{_shared}:a` | string | x | y |\n| `<prefix>{_shared}:b` | set | x | y |"),
        "a field removed" => Document(fields: "| `seq` | n |\n| `name` | v |\n| `p:<key>` | p |"),
        "a channel removed" => Document(channels: "| `<prefix>{_shared}{<namespace>}:wake` | w |", otherChannels: "| `<prefix>{_shared}:controls` | c |"),
        "the version lowered" => Document(version: 1),
        "the version raised without its migration" => Document(version: 3),
        "a key added" => Document(keys: "| `<prefix>{_shared}:a` | hash | x | y |\n| `<prefix>{_shared}:b` | set | x | y |\n| `<prefix>{_shared}:c` | list | x | y |"),
        "a field added" => Document(fields: "| `seq` | n |\n| `name`, `queue`, `size` | v |\n| `p:<key>` | p |"),
        "a channel added" => Document(channels: "| `<prefix>{_shared}{<namespace>}:wake` | w |\n| `<prefix>{_shared}:wake` | w |\n| `<prefix>{_shared}:more` | m |"),
        "a channel moved to the other table" => Document(
            channels: "| `<prefix>{_shared}{<namespace>}:wake` | w |",
            otherChannels: "| `<prefix>{_shared}:wake` | w |\n| `<prefix>{_shared}:controls` | c |"),
        "the version raised with every migration" => Document(version: 3, migrations: "| 1 | layout 1 | `a` |\n| 2 | layout 2 | `b` |\n| 3 | layout 3 | `c` |"),
        "the prose rewritten" => Document(keys: "| `<prefix>{_shared}:a` | hash | other | others |\n| `<prefix>{_shared}:b` | set | other | others |"),
        _ => throw new ArgumentOutOfRangeException(nameof(change), change, "No such change."),
    };

    // A document of two keys, three job-hash fields in two rows, a channel in both channel tables and two migrations.
    private static string Document(
        int version = 2,
        string keys = "| `<prefix>{_shared}:a` | hash | x | y |\n| `<prefix>{_shared}:b` | set | x | y |",
        string fields = "| `seq` | n |\n| `name`, `queue` | v |\n| `p:<key>` | p |",
        string channels = "| `<prefix>{_shared}{<namespace>}:wake` | w |\n| `<prefix>{_shared}:wake` | w |",
        string otherChannels = "| `<prefix>{_shared}:wake` | w |\n| `<prefix>{_shared}:controls` | c |",
        string migrations = "| 1 | layout 1 | `a` |\n| 2 | layout 2 | `b` |") =>
        $"""
        # Redis key layout

        **Layout version {version.ToString(CultureInfo.InvariantCulture)}**

        ## Keys

        | Pattern | Type | Score or value | Written by |
        |---|---|---|---|
        {keys}

        ### The job hash

        | Field | Value |
        |---|---|
        {fields}

        ## Channels

        | Channel | Published when |
        |---|---|
        {channels}

        ## Notifications for SQL stores

        | Channel | Published when |
        |---|---|
        {otherChannels}

        ## Migrating by hand

        | Version | What it changes | Command |
        |---|---|---|
        {migrations}
        """;

    private static string Replace(string text, string old, string replacement)
    {
        text.Should().Contain(old, "the fixture changes the document where it says so");
        return text.Replace(old, replacement, StringComparison.Ordinal);
    }

    private static string RemoveRows(string text, string start)
    {
        text.Should().Contain("\n" + start, "the fixture removes a row the document has");
        return string.Join('\n', text.Split('\n').Where(l => !l.StartsWith(start, StringComparison.Ordinal)));
    }

    private static string AddRowAfter(string text, string start, string row)
    {
        var lines = text.Split('\n').ToList();
        var index = lines.FindIndex(l => l.StartsWith(start, StringComparison.Ordinal));
        index.Should().BeGreaterThanOrEqualTo(0, "the fixture adds a row after one the document has");
        lines.Insert(index + 1, row);
        return string.Join('\n', lines);
    }

    private static string WithVersion(string text, int version) =>
        Replace(text, $"**Layout version {KeyLayout.Parse(text).Version.ToString(CultureInfo.InvariantCulture)}**", $"**Layout version {version.ToString(CultureInfo.InvariantCulture)}**");
}

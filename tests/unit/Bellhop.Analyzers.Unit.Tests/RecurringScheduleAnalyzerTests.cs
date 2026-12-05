using System.Globalization;
using System.Text;
using Bellhop.Analyzers.Tests.TestSupport;
using Bellhop.Scheduling;
using Microsoft.CodeAnalysis;

namespace Bellhop.Analyzers.Tests;

public sealed class RecurringScheduleAnalyzerTests
{
    // Kept with the tests: each is judged by the analyzer and by Schedule.Parse, which must agree.
    public static TheoryData<string> Examples { get; } =
    [
        "0 3 * * *",
        "*/15 * * * *",
        "30 0 3 * * MON-FRI",
        "0 0 29 2 *",
        "0 0 30 2 MON",
        "0 0 1,15 * *",
        "0 0 * * 7",
        "0 0 * jan-MAR sun",
        "5/10 * * * *",
        "\t0 3 * * *  ",
        "@every 00:15:00",
        "@every 1.00:00:00",
        " @every\t00:00:01 ",
        "",
        "   ",
        "* * * *",
        "* * * * * * *",
        "60 * * * *",
        "0 24 * * *",
        "0 0 32 * *",
        "0 0 30 2 *",
        "0 0 * 13 *",
        "0 0 * * 8",
        "0 0 * * FOO",
        "*/0 * * * *",
        "*/60 * * * *",
        "5-1 * * * *",
        "1,,2 * * * *",
        "00001 * * * *",
        "-1 * * * *",
        "@daily",
        "@every",
        "@every 15",
        "@every 00:15",
        "@every 00:00:00",
        "@every 00:00:00.5000000",
        "@every 00:15:00 extra",
    ];

    [Theory]
    [Trait("Req", "TECH-111")]
    [MemberData(nameof(Examples))]
    public async Task FixedExample_IsFlaggedExactlyWhenTheParserRejectsIt(string schedule)
    {
        var flagged = await FlaggedAsync([schedule]);

        flagged.Should().Equal(RejectedByParser([schedule]), "the analyzer and Schedule.Parse must agree on \"{0}\"", schedule);
    }

    [Fact]
    [Trait("Req", "TECH-111")]
    public async Task Property_RandomAndMutatedLiterals_AreFlaggedExactlyWhenTheParserRejectsThem()
    {
        const int Seed = 53;
        var random = new Random(Seed);
        var literals = Enumerable.Range(0, 3000).Select(_ => ScheduleLiterals.Next(random)).ToList();
        literals.Count(l => RejectedByParser([l]).Contains(0)).Should().BeInRange(300, 2700, "the generator should make plenty of both valid and invalid literals");

        foreach (var batch in literals.Chunk(500))
        {
            var flagged = await FlaggedAsync(batch);
            var rejected = RejectedByParser(batch);

            var disagreements = flagged.Except(rejected).Concat(rejected.Except(flagged)).Order().Select(i => batch[i]);
            disagreements.Should().BeEmpty("the analyzer and Schedule.Parse must agree on every literal (seed {0})", Seed);
        }
    }

    [Fact]
    [Trait("Req", "TECH-111")]
    public async Task InvalidSchedule_IsAnErrorAtTheScheduleArgument_WithTheParsersReason()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync("""
            public static class Schedules
            {
                public const string Nightly = "0 25 * * *";
            }

            [JobName("cleanup")]
            [Recurring("hourly-cleanup", "61 * * * *")]
            [Recurring(schedule: Schedules.Nightly, name: "nightly-cleanup")]
            [Recurring("weekly-cleanup", "0 0 * * SUN", TimeMode = TimeMode.Utc)]
            public sealed record Cleanup : IJob;
            """);

        diagnostics.Should().AllSatisfy(d =>
        {
            d.Id.Should().Be("BELLHOP005");
            d.Severity.Should().Be(DiagnosticSeverity.Error);
        });
        diagnostics.Select(AnalyzerRun.Text).Should().Equal("\"61 * * * *\"", "Schedules.Nightly");
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Be(
            "The schedule of the recurring job 'hourly-cleanup' is one the host refuses at start: " +
            "The cron expression \"61 * * * *\" is not valid: the minute field has 61, which is outside 0-59.");
        diagnostics[1].GetMessage(CultureInfo.InvariantCulture).Should().Contain("'nightly-cleanup'").And.Contain("the hour field has 25");
    }

    [Fact]
    [Trait("Req", "TECH-111")]
    public async Task NullSchedule_IsFlagged_AsTheStartWouldFailOnIt()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync("""
            [JobName("cleanup")]
            [Recurring("cleanup", null!)]
            public sealed record Cleanup : IJob;
            """);

        var flagged = diagnostics.Should().ContainSingle().Subject;
        flagged.Id.Should().Be("BELLHOP005");
        flagged.GetMessage(CultureInfo.InvariantCulture).Should().EndWith("the schedule is null");
        FluentActions.Invoking(() => Schedule.Parse(null!)).Should().Throw<ArgumentNullException>();
    }

    // The indexes of the literals the analyzer flags, each on a job type of its own line.
    private static async Task<IReadOnlyList<int>> FlaggedAsync(IReadOnlyList<string> schedules)
    {
        var source = new StringBuilder();
        for (var index = 0; index < schedules.Count; index++)
        {
            source.Append(CultureInfo.InvariantCulture, $"[JobName(\"job-{index}\"), Recurring(\"recurring-{index}\", {Literal(schedules[index])})] public sealed record Job{index} : IJob;\n");
        }

        var diagnostics = await AnalyzerRun.DiagnosticsAsync(source.ToString());
        diagnostics.Should().AllSatisfy(d => d.Id.Should().Be("BELLHOP005"));
        return [.. diagnostics.Select(d => d.Location.GetLineSpan().StartLinePosition.Line).Order()];
    }

    private static List<int> RejectedByParser(IReadOnlyList<string> schedules) =>
        [.. Enumerable.Range(0, schedules.Count).Where(index => !Parses(schedules[index]))];

    private static bool Parses(string schedule)
    {
        try
        {
            Schedule.Parse(schedule);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string Literal(string text)
    {
        var literal = new StringBuilder("\"");
        foreach (var c in text)
        {
            literal.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                _ when c is >= ' ' and <= '~' => c.ToString(),
                _ => $"\\u{(int)c:X4}",
            });
        }

        return literal.Append('"').ToString();
    }
}

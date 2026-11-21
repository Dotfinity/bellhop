using Bellhop.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;

namespace Bellhop.Analyzers.Tests;

public sealed class JobNameAnalyzerTests
{
    [Fact]
    [Trait("Req", "TECH-107")]
    public async Task JobTypeWithoutJobName_IsWarnedAtItsDeclaration()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync("""
            public sealed record SendEmail(string To) : IJob;
            public sealed class Resize : IJob<int>;
            public struct Ping : IJob;
            """);

        var missing = diagnostics.Where(d => d.Id == "BELLHOP001").ToList();
        missing.Select(AnalyzerRun.Text).Should().Equal("SendEmail", "Resize", "Ping");
        missing.Should().AllSatisfy(d => d.Severity.Should().Be(DiagnosticSeverity.Warning));
        missing[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Be(
            "The job type 'SendEmail' has no [JobName], so its jobs are stored under its type name and renaming the type would orphan them");
    }

    [Fact]
    [Trait("Req", "TECH-107")]
    public async Task JobTypeWithJobName_IsNotWarned()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync("""
            [JobName("send-email")]
            public sealed record SendEmail(string To) : IJob;

            [JobName("resize", Aliases = ["resize-v1"])]
            public sealed class Resize : IJob<int>;
            """);

        diagnostics.Where(d => d.Id == "BELLHOP001").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-107")]
    public async Task TypeThatIsNoJob_IsNotWarned()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync("""
            public sealed record Customer(string Name);
            public interface IAuditedJob : IJob;
            public abstract class JobBase : IJob;
            """);

        diagnostics.Where(d => d.Id == "BELLHOP001").Should().BeEmpty("only a type the runtime can store is a job type");
    }

    [Fact]
    [Trait("Req", "TECH-107")]
    public async Task DerivedJobType_NeedsItsOwnJobName_BecauseTheAttributeIsNotInherited()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync("""
            [JobName("export")]
            public class Export : IJob;

            public sealed class NightlyExport : Export;
            """);

        diagnostics.Where(d => d.Id == "BELLHOP001").Select(AnalyzerRun.Text).Should().Equal("NightlyExport");
    }
}

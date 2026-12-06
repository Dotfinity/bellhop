using System.Globalization;
using Bellhop.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;

namespace Bellhop.Analyzers.Tests;

public sealed class JobHandlerAnalyzerTests
{
    private const string _jobs = """
        [JobName("send-email")]
        public sealed record SendEmail(string To) : IJob;

        public sealed class SendEmailHandler : IJobHandler<SendEmail>
        {
            public Task HandleAsync(SendEmail job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
        }

        [JobName("resize")]
        public sealed record Resize(int Width) : IJob<int>;

        public sealed class ResizeHandler : IJobHandler<Resize, int>
        {
            public Task<int> HandleAsync(Resize job, JobContext ctx, CancellationToken ct) => Task.FromResult(job.Width);
        }
        """;

    [Fact]
    [Trait("Req", "TECH-108")]
    public async Task JobTypeWithAHandlerInTheProject_IsNotFlagged()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(_jobs, Startup("b.AddJobsFromAssemblyContaining<SendEmail>()"));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-108")]
    public async Task JobTypeWithNoHandler_IsFlaggedAtItsDeclaration()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(_jobs, Startup("b.AddJobsFromAssemblyContaining<SendEmail>()"), """
            [JobName("archive")]
            public sealed record Archive(Guid Id) : IJob;

            [JobName("render")]
            public sealed record Render(string Page) : IJob<string>;

            // Abstract and generic handlers are not handlers to the runtime: AddJobsFromAssemblyContaining skips them.
            public abstract class ArchiveHandlerBase : IJobHandler<Archive>
            {
                public abstract Task HandleAsync(Archive job, JobContext ctx, CancellationToken ct);
            }
            """);

        var flagged = diagnostics.Should().AllSatisfy(d => d.Id.Should().Be("BELLHOP002")).And.Subject.ToList();
        flagged.Select(AnalyzerRun.Text).Should().Equal("Archive", "Render");
        flagged.Should().AllSatisfy(d => d.Severity.Should().Be(DiagnosticSeverity.Warning));
        flagged[1].GetMessage(CultureInfo.InvariantCulture).Should().Be(
            "The job type 'Render' has no handler: no class in this project implements IJobHandler<Render, string>, so its jobs would wait until they are marked unroutable");
    }

    [Fact]
    [Trait("Req", "TECH-108")]
    public async Task GenericJobType_IsHandledByAHandlerOfAnyOfItsConstructions()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(Startup("b.AddJobsFromAssemblyContaining<Envelope<int>>()"), """
            [JobName("envelope")]
            public sealed record Envelope<T>(T Body) : IJob;

            public sealed class IntEnvelopeHandler : IJobHandler<Envelope<int>>
            {
                public Task HandleAsync(Envelope<int> job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
            }
            """);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-108")]
    public async Task JobTypeRegisteredWithAHandlerOfAGenericClass_IsNotFlagged()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(Startup("b.AddJob<Archive, Bridged<Archive>>()"), """
            [JobName("archive")]
            public sealed record Archive(Guid Id) : IJob;

            public sealed class Bridged<TJob> : IJobHandler<TJob>
                where TJob : IJob
            {
                public Task HandleAsync(TJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
            }
            """);

        diagnostics.Should().BeEmpty("AddJob closes the generic handler over the job type, as the runtime registers it");
    }

    [Fact]
    [Trait("Req", "TECH-108")]
    [Trait("Req", "TECH-109")]
    public async Task ProjectThatDoesNotConfigureBellhop_IsNotJudged_AsAContractsProjectWouldBeWronglyFlagged()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(_jobs, """
            [JobName("archive")]
            public sealed record Archive(Guid Id) : IJob;
            """);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-109")]
    public async Task HandlerRegisteredWithAddJob_IsNotFlagged()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(_jobs, Startup("b.AddJob<SendEmail, SendEmailHandler>().AddJob<Resize, ResizeHandler>()"));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-109")]
    public async Task HandlerOfAScannedAssembly_IsNotFlagged()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(_jobs, Startup("b.AddJob<SendEmail, SendEmailHandler>().AddJobsFromAssemblyContaining<ResizeHandler>()"));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-109")]
    public async Task HandlerWhoseJobTypeNoRegistrationAdds_IsFlaggedAtItsDeclaration()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(_jobs, Startup("b.AddJob<SendEmail, SendEmailHandler>()"));

        var flagged = diagnostics.Should().ContainSingle().Subject;
        flagged.Id.Should().Be("BELLHOP003");
        flagged.Severity.Should().Be(DiagnosticSeverity.Warning);
        AnalyzerRun.Text(flagged).Should().Be("ResizeHandler");
        flagged.GetMessage(CultureInfo.InvariantCulture).Should().Be(
            "The handler 'ResizeHandler' handles 'Resize', which no registration in this project adds: call AddJob<Resize, ResizeHandler>() or AddJobsFromAssemblyContaining<T>() over this assembly");
    }

    [Fact]
    [Trait("Req", "TECH-109")]
    public async Task HandlerIsFlagged_InAnApplicationWithTopLevelStatements()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(
            OutputKind.ConsoleApplication,
            _jobs,
            """
            var services = new ServiceCollection();
            services.AddBellhop(b => b.UseInMemoryStore().AddJob<Resize, ResizeHandler>().AddWorker());
            """);

        diagnostics.Select(d => (d.Id, AnalyzerRun.Text(d))).Should().Equal(("BELLHOP003", "SendEmailHandler"));
    }

    [Fact]
    [Trait("Req", "TECH-108")]
    [Trait("Req", "TECH-109")]
    public async Task AddJobOverTypeParameters_LeavesEveryJobAndHandlerUnjudged_SinceItCouldAddAny()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(_jobs, Startup("Registrations.Add<Resize, ResizeHandler>(b)"), """
            [JobName("archive")]
            public sealed record Archive(Guid Id) : IJob;

            public static class Registrations
            {
                public static BellhopBuilder Add<TJob, THandler>(BellhopBuilder builder)
                    where TJob : notnull
                    where THandler : class => builder.AddJob<TJob, THandler>();
            }
            """);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-109")]
    public async Task HandlerOfAJobTypeThatAScanOfAReferencedAssemblyRegisters_IsNotFlagged()
    {
        var library = AnalyzerRun.Compile("Library", OutputKind.DynamicallyLinkedLibrary, [], """
            [JobName("shared")]
            public sealed record SharedJob : IJob;

            public sealed class SharedJobHandler : IJobHandler<SharedJob>
            {
                public Task HandleAsync(SharedJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
            }
            """);
        var application = AnalyzerRun.Compile("Application", OutputKind.DynamicallyLinkedLibrary, [library], _jobs, Startup("b.AddJobsFromAssemblyContaining<SharedJob>().AddJob<SendEmail, SendEmailHandler>()"), """
            public sealed class LocalSharedJobHandler : IJobHandler<SharedJob>
            {
                public Task HandleAsync(SharedJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
            }
            """);

        var diagnostics = await AnalyzerRun.DiagnosticsAsync(application);

        diagnostics.Select(d => (d.Id, AnalyzerRun.Text(d))).Should().Equal(("BELLHOP003", "ResizeHandler"));
    }

    [Fact]
    [Trait("Req", "TECH-109")]
    public async Task ScanOverATypeParameter_LeavesHandlersUnjudged_ButNotJobTypes()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync(_jobs, Startup("Registrations.Scan<Resize>(b)"), """
            [JobName("archive")]
            public sealed record Archive(Guid Id) : IJob;

            public static class Registrations
            {
                public static BellhopBuilder Scan<T>(BellhopBuilder builder) => builder.AddJobsFromAssemblyContaining<T>();
            }
            """);

        diagnostics.Select(d => (d.Id, AnalyzerRun.Text(d))).Should().Equal(("BELLHOP002", "Archive"));
    }

    [Fact]
    [Trait("Req", "TECH-108")]
    [Trait("Req", "TECH-109")]
    public async Task BuilderHandedToGenericCodeInAnotherAssembly_LeavesEverythingUnjudged_SinceItCanRegisterThisProjectsTypes()
    {
        var library = AnalyzerRun.Compile("Library", OutputKind.DynamicallyLinkedLibrary, [], """
            public static class Modules
            {
                public static BellhopBuilder AddModule<TMarker>(this BellhopBuilder builder) => builder.AddJobsFromAssemblyContaining<TMarker>();
            }
            """);
        var application = AnalyzerRun.Compile("Application", OutputKind.DynamicallyLinkedLibrary, [library], _jobs, Startup("b.AddModule<SendEmail>()"), """
            [JobName("archive")]
            public sealed record Archive(Guid Id) : IJob;
            """);

        (await AnalyzerRun.DiagnosticsAsync(application)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-109")]
    public async Task BuilderHandedToNonGenericCodeInAnotherAssembly_StillLeavesThisProjectsHandlersFlagged_SinceItCannotNameThem()
    {
        var library = AnalyzerRun.Compile("Library", OutputKind.DynamicallyLinkedLibrary, [], """
            public static class Modules
            {
                public static BellhopBuilder AddOrders(this BellhopBuilder builder) => builder.UseInMemoryStore();
            }
            """);
        var application = AnalyzerRun.Compile("Application", OutputKind.DynamicallyLinkedLibrary, [library], _jobs, Startup("b.AddOrders().AddJob<SendEmail, SendEmailHandler>()"));

        var diagnostics = await AnalyzerRun.DiagnosticsAsync(application);

        diagnostics.Select(d => (d.Id, AnalyzerRun.Text(d))).Should().Equal(("BELLHOP003", "ResizeHandler"));
    }

    [Fact]
    [Trait("Req", "TECH-108")]
    [Trait("Req", "TECH-109")]
    public async Task ConfigurationDelegateFromAnotherAssembly_LeavesEverythingUnjudged()
    {
        var library = AnalyzerRun.Compile("Library", OutputKind.DynamicallyLinkedLibrary, [], """
            public static class Shared
            {
                public static readonly Action<BellhopBuilder> Configure = builder => builder.UseInMemoryStore();
            }
            """);
        var application = AnalyzerRun.Compile("Application", OutputKind.DynamicallyLinkedLibrary, [library], _jobs, """
            public static class Startup
            {
                public static IServiceCollection Configure(IServiceCollection services) => services.AddBellhop(Shared.Configure);
            }
            """);

        (await AnalyzerRun.DiagnosticsAsync(application)).Should().BeEmpty();
    }

    private static string Startup(string registrations) => $$"""
        public static class Startup
        {
            public static IServiceCollection Configure(IServiceCollection services) =>
                services.AddBellhop(b => {{registrations}});
        }
        """;
}

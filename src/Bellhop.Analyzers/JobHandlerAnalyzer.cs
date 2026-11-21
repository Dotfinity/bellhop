using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Bellhop.Analyzers;

/// <summary>
/// Reports a job type with no handler (BELLHOP002) and a handler whose job type no registration adds (BELLHOP003).
/// </summary>
/// <remarks>
/// One compilation is all an analyzer sees, so both are reported only in a project that configures Bellhop: one that
/// calls AddBellhop, AddJob or AddJobsFromAssemblyContaining. A project of job contracts, which does none of these,
/// is left alone.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JobHandlerAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [BellhopDiagnostics.JobWithoutHandler, BellhopDiagnostics.HandlerWithoutRegistration];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        // Generated handlers and registrations count; diagnostics in generated code are still not reported.
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (BellhopTypes.From(start.Compilation) is not { } types)
            {
                return;
            }

            var project = new ProjectJobs(types, start.Compilation.Assembly);
            start.RegisterSymbolAction(symbol => project.Declare((INamedTypeSymbol)symbol.Symbol), SymbolKind.NamedType);
            start.RegisterOperationAction(operation => project.Call((IInvocationOperation)operation.Operation), OperationKind.Invocation);
            start.RegisterCompilationEndAction(project.Report);
        });
    }
}

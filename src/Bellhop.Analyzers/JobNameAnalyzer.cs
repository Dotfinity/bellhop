using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Bellhop.Analyzers;

/// <summary>Warns about a job type without an explicit [JobName] (BELLHOP001).</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JobNameAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [BellhopDiagnostics.MissingJobName];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (BellhopTypes.From(start.Compilation) is not { JobName: { } jobName } types)
            {
                return;
            }

            start.RegisterSymbolAction(
                symbol =>
                {
                    var type = (INamedTypeSymbol)symbol.Symbol;
                    if (types.IsJob(type) &&
                        !type.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, jobName)))
                    {
                        symbol.ReportDiagnostic(Diagnostic.Create(
                            BellhopDiagnostics.MissingJobName, type.Locations[0], type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                    }
                },
                SymbolKind.NamedType);
        });
    }
}

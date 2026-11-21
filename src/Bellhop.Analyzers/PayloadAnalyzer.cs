using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Bellhop.Analyzers;

/// <summary>Reports a job type whose payload System.Text.Json cannot serialize (BELLHOP004).</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PayloadAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [BellhopDiagnostics.UnserializablePayload];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (BellhopTypes.From(start.Compilation) is not { } types)
            {
                return;
            }

            var rules = new PayloadRules(start.Compilation);
            start.RegisterSymbolAction(
                symbol =>
                {
                    var type = (INamedTypeSymbol)symbol.Symbol;
                    if (types.IsJob(type) && rules.FindProblem(type) is { } problem)
                    {
                        symbol.ReportDiagnostic(Diagnostic.Create(
                            BellhopDiagnostics.UnserializablePayload,
                            type.Locations[0],
                            type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                            problem));
                    }
                },
                SymbolKind.NamedType);
        });
    }
}

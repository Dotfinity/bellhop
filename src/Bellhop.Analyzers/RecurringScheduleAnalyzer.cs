using System.Collections.Immutable;
using Bellhop.Scheduling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Bellhop.Analyzers;

/// <summary>
/// Reports a [Recurring] schedule that the host would refuse at start (BELLHOP005). The verdict is the runtime's own:
/// the schedule is read by the code Schedule.Parse uses, compiled into this assembly.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RecurringScheduleAnalyzer : DiagnosticAnalyzer
{
    private const string _scheduleParameter = "schedule";

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [BellhopDiagnostics.InvalidSchedule];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.GetTypeByMetadataName("Bellhop.Attributes.RecurringAttribute") is not { } recurring)
            {
                return;
            }

            start.RegisterSymbolAction(
                symbol =>
                {
                    foreach (var attribute in symbol.Symbol.GetAttributes())
                    {
                        if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, recurring))
                        {
                            Check(symbol, attribute);
                        }
                    }
                },
                SymbolKind.NamedType);
        });
    }

    private static void Check(SymbolAnalysisContext context, AttributeData attribute)
    {
        var index = ArgumentIndex(attribute, _scheduleParameter);
        if (index < 0 || FindProblem(attribute.ConstructorArguments[index].Value as string) is not { } problem)
        {
            return;
        }

        var nameIndex = ArgumentIndex(attribute, "name");
        var name = nameIndex < 0 ? "" : attribute.ConstructorArguments[nameIndex].Value as string ?? "";
        context.ReportDiagnostic(Diagnostic.Create(
            BellhopDiagnostics.InvalidSchedule, ScheduleLocation(attribute, index, context.CancellationToken), name, problem));
    }

    // By name, so a constructor added to [Recurring] later is read the same way. Arguments are in parameter order.
    private static int ArgumentIndex(AttributeData attribute, string parameter)
    {
        if (attribute.AttributeConstructor is not { } constructor)
        {
            return -1;
        }

        for (var index = 0; index < constructor.Parameters.Length && index < attribute.ConstructorArguments.Length; index++)
        {
            if (constructor.Parameters[index].Name == parameter)
            {
                return attribute.ConstructorArguments[index].Kind == TypedConstantKind.Error ? -1 : index;
            }
        }

        return -1;
    }

    private static string? FindProblem(string? schedule)
    {
        if (schedule is null)
        {
            return "the schedule is null";
        }

        try
        {
            ScheduleSyntax.Read(schedule, out _);
            return null;
        }
        catch (FormatException exception)
        {
            return exception.Message;
        }
    }

    // The schedule argument itself, written by position or as schedule: ..., or the whole attribute.
    private static Location? ScheduleLocation(AttributeData attribute, int index, CancellationToken ct)
    {
        if (attribute.ApplicationSyntaxReference?.GetSyntax(ct) is not AttributeSyntax { ArgumentList: { } list } syntax)
        {
            return null;
        }

        var named = list.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == _scheduleParameter);
        if (named is not null)
        {
            return named.Expression.GetLocation();
        }

        return index < list.Arguments.Count && list.Arguments[index] is { NameColon: null, NameEquals: null } positional
            ? positional.Expression.GetLocation()
            : syntax.GetLocation();
    }
}

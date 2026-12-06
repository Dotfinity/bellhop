using System.Collections.Immutable;
using Bellhop.Jobs;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Bellhop.Analyzers.Tests.TestSupport;

/// <summary>
/// Compiles C# source against Bellhop and the shared framework, as an application's build would, and runs the Bellhop
/// analyzers over it. Source that does not compile fails the test, so no test passes on code the compiler rejects.
/// </summary>
public static class AnalyzerRun
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> _references = new(LoadReferences);

    public static ImmutableArray<DiagnosticAnalyzer> AllAnalyzers { get; } =
        [new JobNameAnalyzer(), new JobHandlerAnalyzer(), new PayloadAnalyzer(), new RecurringScheduleAnalyzer()];

    /// <summary>The Bellhop diagnostics, ordered by position.</summary>
    public static async Task<IReadOnlyList<Diagnostic>> DiagnosticsAsync(params string[] sources) =>
        await DiagnosticsAsync(OutputKind.DynamicallyLinkedLibrary, sources);

    public static Task<IReadOnlyList<Diagnostic>> DiagnosticsAsync(OutputKind kind, params string[] sources) =>
        DiagnosticsAsync(Compile(kind, sources));

    public static async Task<IReadOnlyList<Diagnostic>> DiagnosticsAsync(Compilation compilation)
    {
        var exceptions = new List<Exception>();
        var options = new CompilationWithAnalyzersOptions(
            new AnalyzerOptions([]),
            (exception, _, _) =>
            {
                lock (exceptions)
                {
                    exceptions.Add(exception);
                }
            },
            concurrentAnalysis: true,
            logAnalyzerExecutionTime: false);

        var diagnostics = await compilation.WithAnalyzers(AllAnalyzers, options)
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);

        exceptions.Should().BeEmpty("an analyzer must not throw");
        return [.. diagnostics.Where(d => d.Id.StartsWith("BELLHOP", StringComparison.Ordinal)).OrderBy(d => d.Location.SourceSpan.Start)];
    }

    /// <summary>Compiles the sources, failing on any compiler error.</summary>
    public static CSharpCompilation Compile(OutputKind kind, params string[] sources) => Compile("Application", kind, [], sources);

    /// <summary>Compiles the sources as the named assembly, over the given compilations too, failing on any compiler error.</summary>
    public static CSharpCompilation Compile(string assemblyName, OutputKind kind, IEnumerable<Compilation> references, params string[] sources)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var trees = sources.Select((source, index) => CSharpSyntaxTree.ParseText(source, parse, path: $"Source{index}.cs", cancellationToken: TestContext.Current.CancellationToken));
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(_globalUsings, parse, path: "GlobalUsings.cs"), .. trees],
            [.. _references.Value, .. references.Select(r => r.ToMetadataReference())],
            new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Enable));

        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        errors.Should().BeEmpty("the test's source must compile");
        return compilation;
    }

    /// <summary>The text a diagnostic's location covers.</summary>
    public static string Text(Diagnostic diagnostic) =>
        diagnostic.Location.SourceTree!.GetText(TestContext.Current.CancellationToken).ToString(diagnostic.Location.SourceSpan);

    private const string _globalUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Bellhop;
        global using Bellhop.Attributes;
        global using Bellhop.Jobs;
        global using Bellhop.Scheduling;
        global using Microsoft.Extensions.DependencyInjection;
        """;

    // The shared framework this process runs on, and Bellhop with the Microsoft.Extensions packages beside it.
    private static ImmutableArray<MetadataReference> LoadReferences()
    {
        var framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var bellhop = Path.GetDirectoryName(typeof(IJob).Assembly.Location)!;
        var files = Directory.GetFiles(framework, "*.dll")
            .Concat(Directory.GetFiles(bellhop, "Microsoft.Extensions.*.dll"))
            .Append(typeof(IJob).Assembly.Location)
            .Where(IsManagedAssembly);

        return [.. files.Select(file => (MetadataReference)MetadataReference.CreateFromFile(file))];
    }

    private static bool IsManagedAssembly(string path)
    {
        try
        {
            System.Reflection.AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}

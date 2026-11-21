using Microsoft.CodeAnalysis;

namespace Bellhop.Analyzers;

/// <summary>Bellhop's job contract as one compilation sees it, and the runtime's rules for what is a job and a handler.</summary>
internal sealed class BellhopTypes
{
    private BellhopTypes(
        INamedTypeSymbol job, INamedTypeSymbol resultJob, INamedTypeSymbol handler, INamedTypeSymbol resultHandler, Compilation compilation)
    {
        Job = job;
        ResultJob = resultJob;
        Handler = handler;
        ResultHandler = resultHandler;
        JobName = compilation.GetTypeByMetadataName("Bellhop.Attributes.JobNameAttribute");
        Builder = compilation.GetTypeByMetadataName("Bellhop.BellhopBuilder");
        Registration = compilation.GetTypeByMetadataName("Microsoft.Extensions.DependencyInjection.BellhopServiceCollectionExtensions");
    }

    public INamedTypeSymbol Job { get; }

    public INamedTypeSymbol ResultJob { get; }

    public INamedTypeSymbol Handler { get; }

    public INamedTypeSymbol ResultHandler { get; }

    public INamedTypeSymbol? JobName { get; }

    public INamedTypeSymbol? Builder { get; }

    public INamedTypeSymbol? Registration { get; }

    /// <summary>The contract, or null when the compilation does not reference Bellhop.</summary>
    public static BellhopTypes? From(Compilation compilation)
    {
        var job = compilation.GetTypeByMetadataName("Bellhop.Jobs.IJob");
        var resultJob = compilation.GetTypeByMetadataName("Bellhop.Jobs.IJob`1");
        var handler = compilation.GetTypeByMetadataName("Bellhop.Jobs.IJobHandler`1");
        var resultHandler = compilation.GetTypeByMetadataName("Bellhop.Jobs.IJobHandler`2");
        return job is null || resultJob is null || handler is null || resultHandler is null
            ? null
            : new BellhopTypes(job, resultJob, handler, resultHandler, compilation);
    }

    /// <summary>
    /// A class or struct that implements IJob or IJob&lt;TResult&gt; and can have instances: what the runtime stores.
    /// </summary>
    public bool IsJob(INamedTypeSymbol type) =>
        type.TypeKind is TypeKind.Class or TypeKind.Struct &&
        !type.IsAbstract &&
        !type.IsStatic &&
        type.AllInterfaces.Any(i =>
            SymbolEqualityComparer.Default.Equals(i, Job) || SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, ResultJob));

    /// <summary>
    /// The job types a handler handles, as AddJobsFromAssemblyContaining finds them: only a concrete, non-generic class
    /// is a handler.
    /// </summary>
    public IEnumerable<ITypeSymbol> HandledJobs(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic || HasTypeParameters(type))
        {
            return [];
        }

        return type.AllInterfaces
            .Where(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, Handler) ||
                SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, ResultHandler))
            .Select(i => i.TypeArguments[0]);
    }

    /// <summary>The handler interface a job type needs, as the developer would write it.</summary>
    public string HandlerShape(INamedTypeSymbol job)
    {
        var result = job.AllInterfaces.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, ResultJob));
        var name = job.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        return result is null
            ? $"IJobHandler<{name}>"
            : $"IJobHandler<{name}, {result.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}>";
    }

    private static bool HasTypeParameters(INamedTypeSymbol type)
    {
        for (var at = type; at is not null; at = at.ContainingType)
        {
            if (at.TypeParameters.Length > 0)
            {
                return true;
            }
        }

        return false;
    }
}

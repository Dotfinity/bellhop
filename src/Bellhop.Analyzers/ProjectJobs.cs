using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Bellhop.Analyzers;

/// <summary>
/// What one compilation declares and registers: its job types, its handlers and its Bellhop registration calls,
/// gathered while it is analysed and judged at its end.
/// </summary>
internal sealed class ProjectJobs(BellhopTypes types, IAssemblySymbol assembly)
{
    private readonly object _gate = new();
    private readonly List<INamedTypeSymbol> _jobs = [];
    private readonly List<(INamedTypeSymbol Handler, ITypeSymbol Job)> _handlers = [];
    private readonly HashSet<ITypeSymbol> _addedJobs = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IAssemblySymbol> _scannedAssemblies = new(SymbolEqualityComparer.Default);
    private bool _configuresBellhop;
    private bool _hasUnknownAddJob;
    private bool _hasUnknownScan;

    public void Declare(INamedTypeSymbol type)
    {
        var isJob = types.IsJob(type);
        var handled = types.HandledJobs(type).ToList();
        lock (_gate)
        {
            if (isJob)
            {
                _jobs.Add(type);
            }

            _handlers.AddRange(handled.Select(job => (type, job)));
        }
    }

    public void Call(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        var owner = method.ContainingType;
        var isBuilder = SymbolEqualityComparer.Default.Equals(owner, types.Builder);
        var isAddBellhop = SymbolEqualityComparer.Default.Equals(owner, types.Registration) && method.Name == "AddBellhop";
        if (HandsTheBuilderToUnseenGenericCode(invocation) || (isAddBellhop && !IsSeenConfiguration(invocation)))
        {
            lock (_gate)
            {
                _hasUnknownAddJob = true;
            }
        }

        if (!isBuilder && !isAddBellhop)
        {
            return;
        }

        lock (_gate)
        {
            switch (method.Name)
            {
                case "AddJob" when isBuilder && method.TypeArguments.Length == 2:
                    _configuresBellhop = true;
                    if (method.TypeArguments.Any(t => t is ITypeParameterSymbol))
                    {
                        _hasUnknownAddJob = true;
                    }
                    else
                    {
                        _addedJobs.Add(method.TypeArguments[0]);
                    }

                    break;
                case "AddJobsFromAssemblyContaining" when isBuilder && method.TypeArguments.Length == 1:
                    _configuresBellhop = true;
                    if (method.TypeArguments[0] is ITypeParameterSymbol || method.TypeArguments[0].ContainingAssembly is null)
                    {
                        _hasUnknownScan = true;
                    }
                    else
                    {
                        _scannedAssemblies.Add(method.TypeArguments[0].ContainingAssembly);
                    }

                    break;
                case "AddBellhop":
                    _configuresBellhop = true;
                    break;
            }
        }
    }

    public void Report(CompilationAnalysisContext context)
    {
        // Every callback has run by now, so the collections no longer change. An AddJob over type parameters could
        // add any job type with any handler, so nothing can be judged.
        if (!_configuresBellhop || _hasUnknownAddJob)
        {
            return;
        }

        // AddJob may name a handler of a generic class, closed there, which no declaration in the project shows.
        foreach (var job in _jobs)
        {
            if (!_handlers.Any(h => Handles(h.Job, job)) && !_addedJobs.Any(added => Handles(added, job)))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    BellhopDiagnostics.JobWithoutHandler, job.Locations[0], Display(job), types.HandlerShape(job)));
            }
        }

        // A scan of this assembly adds every one of them; a scan of an unknown assembly could.
        if (_hasUnknownScan || _scannedAssemblies.Contains(assembly))
        {
            return;
        }

        var registered = new HashSet<ITypeSymbol>(_addedJobs, SymbolEqualityComparer.Default);
        foreach (var scanned in _scannedAssemblies)
        {
            registered.UnionWith(HandledJobsIn(scanned.GlobalNamespace));
        }

        foreach (var (handler, job) in _handlers.Where(h => !registered.Contains(h.Job)))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                BellhopDiagnostics.HandlerWithoutRegistration, handler.Locations[0], Display(handler), Display(job), Display(job), Display(handler)));
        }
    }

    // Generic code in another assembly can register this project's types, closed over them where it is called, in
    // calls this analyzer never sees. Non-generic code there cannot name them.
    private bool HandsTheBuilderToUnseenGenericCode(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod;
        if (!method.IsGenericMethod && !method.ContainingType.IsGenericType)
        {
            return false;
        }

        var where = method.ContainingAssembly;
        if (SymbolEqualityComparer.Default.Equals(where, assembly) || SymbolEqualityComparer.Default.Equals(where, types.Builder?.ContainingAssembly))
        {
            return false;
        }

        return IsBuilder(invocation.Instance?.Type) || invocation.Arguments.Any(a => IsBuilder(a.Value.Type));
    }

    // AddBellhop's configure delegate: a lambda or a method whose calls are seen, or one that cannot add this
    // project's types. A delegate from anywhere else could do anything.
    private static bool IsSeenConfiguration(IInvocationOperation invocation)
    {
        var configure = invocation.Arguments.FirstOrDefault(a => a.Parameter?.Name == "configure")?.Value;
        while (configure is IConversionOperation conversion)
        {
            configure = conversion.Operand;
        }

        return configure switch
        {
            null or ILiteralOperation or IDefaultValueOperation => true,
            IDelegateCreationOperation { Target: IAnonymousFunctionOperation } => true,
            IDelegateCreationOperation { Target: IMethodReferenceOperation reference } =>
                reference.Method.Locations.Any(l => l.IsInSource) || (!reference.Method.IsGenericMethod && !reference.Method.ContainingType.IsGenericType),
            _ => false,
        };
    }

    private bool IsBuilder(ITypeSymbol? type) => type is not null && SymbolEqualityComparer.Default.Equals(type, types.Builder);

    // A generic job type is handled by a handler of any of its constructions.
    private static bool Handles(ITypeSymbol handled, INamedTypeSymbol job) =>
        SymbolEqualityComparer.Default.Equals(job.IsGenericType ? handled.OriginalDefinition : handled, job);

    private IEnumerable<ITypeSymbol> HandledJobsIn(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is INamespaceOrTypeSymbol nested)
            {
                if (member is INamedTypeSymbol type)
                {
                    foreach (var job in types.HandledJobs(type))
                    {
                        yield return job;
                    }
                }

                foreach (var job in HandledJobsIn(nested))
                {
                    yield return job;
                }
            }
        }
    }

    private static string Display(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
}

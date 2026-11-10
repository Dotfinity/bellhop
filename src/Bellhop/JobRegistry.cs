using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Bellhop;

/// <summary>A registered job type: its stable name, aliases and handler.</summary>
internal sealed class JobRegistration
{
    public JobRegistration(
        string name,
        IReadOnlyList<string> aliases,
        string? display,
        Type jobType,
        Type? resultType,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type handlerType,
        Type handlerServiceType,
        MethodInfo handleMethod,
        JobMetadata attributeMetadata)
    {
        Name = name;
        Aliases = aliases;
        Display = display;
        JobType = jobType;
        ResultType = resultType;
        HandlerType = handlerType;
        HandlerServiceType = handlerServiceType;
        HandleMethod = handleMethod;
        AttributeMetadata = attributeMetadata;
    }

    /// <summary>The name new jobs of this type are stored under.</summary>
    public string Name { get; }

    /// <summary>Earlier names; stored jobs with one of them resolve to this registration.</summary>
    public IReadOnlyList<string> Aliases { get; }

    public string? Display { get; }

    public Type JobType { get; }

    /// <summary>The TResult of IJob&lt;TResult&gt;, or null for a job without a result.</summary>
    public Type? ResultType { get; }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type HandlerType { get; }

    /// <summary>The closed IJobHandler interface the handler is resolved as.</summary>
    public Type HandlerServiceType { get; }

    /// <summary>HandleAsync of <see cref="HandlerServiceType"/>, which every execution calls.</summary>
    public MethodInfo HandleMethod { get; }

    /// <summary>The name and its aliases: every name a stored job of this type can have.</summary>
    public IEnumerable<string> StoredNames => Aliases.Prepend(Name);

    public JobMetadata AttributeMetadata { get; }
}

/// <summary>
/// The job name table: the only way from a stored job name to a job type and its handler. Stored data never
/// names a type; it names a registration.
/// </summary>
/// <remarks>
/// Registration happens while services are configured. Lookups are lock-free and safe to run while another
/// registration is being added.
/// </remarks>
internal sealed class JobRegistry
{
    private const DynamicallyAccessedMemberTypes HandlerMembers =
        DynamicallyAccessedMemberTypes.Interfaces | DynamicallyAccessedMemberTypes.PublicConstructors;

    // The open methods, kept by the trimmer because they are named here; each registration closes one over its types.
    private static readonly MethodInfo PlainHandleMethod = typeof(IJobHandler<>).GetMethod(nameof(IJobHandler<IJob>.HandleAsync))!;
    private static readonly MethodInfo ResultHandleMethod = typeof(IJobHandler<,>).GetMethod(nameof(IJobHandler<IJob>.HandleAsync))!;

    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, JobRegistration> _byName = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Type, JobRegistration> _byType = new();
    private readonly ConcurrentDictionary<Type, JobMetadataBuilder> _fluent = new();

    public ICollection<JobRegistration> Registrations => _byType.Values;

    /// <summary>
    /// Every name and alias this node has a handler for that a store can keep. A name no store can keep was never
    /// stored, so leaving it out loses nothing.
    /// </summary>
    public List<string> HandledNames() =>
        Registrations
            .SelectMany(r => r.StoredNames)
            .Where(name => NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength) is null)
            .ToList();

    /// <summary>
    /// Registers a job type with its handler. Registering the same pair again is a no-op; anything that would make
    /// one stored name mean two things fails with a message naming both sides.
    /// </summary>
    public JobRegistration Register(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type jobType,
        [DynamicallyAccessedMembers(HandlerMembers)] Type handlerType)
    {
        ArgumentNullException.ThrowIfNull(jobType);
        ArgumentNullException.ThrowIfNull(handlerType);

        var resultType = GetResultType(jobType);
        var handlerServiceType = GetHandlerServiceType(jobType, resultType, handlerType);
        var handleMethod = (MethodInfo)MethodBase.GetMethodFromHandle(
            (resultType is null ? PlainHandleMethod : ResultHandleMethod).MethodHandle, handlerServiceType.TypeHandle)!;
        var (name, aliases, display) = GetIdentity(jobType);
        var attributeMetadata = JobMetadata.FromAttributes(jobType);

        lock (_gate)
        {
            if (_byType.TryGetValue(jobType, out var existing))
            {
                return existing.HandlerType == handlerType
                    ? existing
                    : throw new InvalidOperationException(
                        $"The job type {jobType.FullName} is already registered with the handler {existing.HandlerType.FullName}; " +
                        $"it cannot also be handled by {handlerType.FullName}. A job type has exactly one handler.");
            }

            foreach (var identifier in aliases.Prepend(name))
            {
                if (_byName.TryGetValue(identifier, out var owner))
                {
                    throw new InvalidOperationException(
                        $"The job name \"{identifier}\" of {jobType.FullName} is already used by {owner.JobType.FullName} " +
                        $"(as its {(owner.Name == identifier ? "name" : "alias")}). Give one of them a distinct [JobName].");
                }
            }

            var registration = new JobRegistration(
                name, aliases, display, jobType, resultType, handlerType, handlerServiceType, handleMethod, attributeMetadata);

            foreach (var identifier in aliases.Prepend(name))
            {
                _byName[identifier] = registration;
            }

            _byType[jobType] = registration;
            return registration;
        }
    }

    /// <summary>Resolves a name read from storage, by name or alias. Nothing else in the name is interpreted.</summary>
    public bool TryResolve(string? storedName, [NotNullWhen(true)] out JobRegistration? registration)
    {
        if (storedName is null)
        {
            registration = null;
            return false;
        }

        return _byName.TryGetValue(storedName, out registration);
    }

    public bool TryGet(Type jobType, [NotNullWhen(true)] out JobRegistration? registration) =>
        _byType.TryGetValue(jobType, out registration);

    /// <summary>The fluent metadata of a job type; may be called before or after the type is registered.</summary>
    public JobMetadataBuilder Configure(Type jobType)
    {
        ArgumentNullException.ThrowIfNull(jobType);
        return _fluent.GetOrAdd(jobType, static _ => new JobMetadataBuilder());
    }

    /// <summary>The job type's metadata: fluent values over attribute values. Global defaults are not applied.</summary>
    public JobMetadata GetMetadata(JobRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return _fluent.TryGetValue(registration.JobType, out var fluent)
            ? fluent.Metadata.Over(registration.AttributeMetadata)
            : registration.AttributeMetadata;
    }

    /// <summary>
    /// Problems that show only once every registration call has run: fluent configuration of a job type that was never
    /// registered, and one recurring name declared by two job types. Empty when there are none.
    /// </summary>
    public IReadOnlyList<string> FindConfigurationProblems()
    {
        var problems = new List<string>();
        foreach (var jobType in _fluent.Keys.Where(t => !_byType.ContainsKey(t)).OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            problems.Add(
                $"{jobType.FullName} is configured with ConfigureJob or AddRecurring but is not registered; " +
                $"register it with AddJob<{jobType.Name}, THandler>() or AddJobsFromAssemblyContaining<T>().");
        }

        var owners = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var registration in _byType.Values.OrderBy(r => r.JobType.FullName, StringComparer.Ordinal))
        {
            foreach (var name in GetMetadata(registration).Recurring.Keys.Order(StringComparer.Ordinal))
            {
                if (!owners.TryAdd(name, registration.JobType))
                {
                    problems.Add(
                        $"The recurring job \"{name}\" is declared by both {owners[name].FullName} and " +
                        $"{registration.JobType.FullName}; give each recurring job its own name.");
                }
            }
        }

        return problems;
    }

    private static Type? GetResultType([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type jobType)
    {
        if (jobType.ContainsGenericParameters)
        {
            throw new InvalidOperationException(
                $"The job type {jobType} is an open generic type; only a closed type can be a job.");
        }

        var interfaces = jobType.GetInterfaces();
        var isPlainJob = interfaces.Contains(typeof(IJob));
        var resultTypes = interfaces
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IJob<>))
            .Select(i => i.GetGenericArguments()[0])
            .ToList();

        return (isPlainJob, resultTypes.Count) switch
        {
            (true, 0) => null,
            (false, 1) => resultTypes[0],
            (false, 0) => throw new InvalidOperationException(
                $"The type {jobType.FullName} is not a job: it implements neither IJob nor IJob<TResult>."),
            _ => throw new InvalidOperationException(
                $"The job type {jobType.FullName} implements more than one of IJob and IJob<TResult>; " +
                "it must implement exactly one, so its handler shape is unambiguous."),
        };
    }

    private static Type GetHandlerServiceType(
        Type jobType,
        Type? resultType,
        [DynamicallyAccessedMembers(HandlerMembers)] Type handlerType)
    {
        if (!handlerType.IsClass || handlerType.IsAbstract || handlerType.ContainsGenericParameters)
        {
            throw new InvalidOperationException(
                $"The handler {handlerType} of {jobType.FullName} must be a concrete, non-generic class.");
        }

        var expected = resultType is null ? typeof(IJobHandler<>) : typeof(IJobHandler<,>);
        foreach (var candidate in handlerType.GetInterfaces())
        {
            if (candidate.IsGenericType &&
                candidate.GetGenericTypeDefinition() == expected &&
                candidate.GetGenericArguments()[0] == jobType)
            {
                return candidate;
            }
        }

        var shape = resultType is null
            ? $"IJobHandler<{jobType.Name}>"
            : $"IJobHandler<{jobType.Name}, {resultType.Name}>";
        throw new InvalidOperationException(
            $"The handler {handlerType.FullName} does not implement {shape}, so it cannot handle {jobType.FullName}.");
    }

    private static (string Name, IReadOnlyList<string> Aliases, string? Display) GetIdentity(Type jobType)
    {
        var attribute = jobType.GetCustomAttribute<JobNameAttribute>(inherit: false);
        if (attribute is null)
        {
            // Type.Name of a closed generic is "Envelope`1" for every type argument, so it cannot identify the job.
            if (jobType.IsGenericType)
            {
                throw new InvalidOperationException(
                    $"The generic job type {jobType} needs a [JobName]; its simple name would be shared by every type argument.");
            }

            return (jobType.Name, [], null);
        }

        if (!JobMetadataRules.IsValidIdentifier(attribute.Name))
        {
            throw new InvalidOperationException(
                $"[JobName] on {jobType.FullName} has the invalid name {JobMetadataRules.Quote(attribute.Name)}: " +
                "it must not be blank or start or end with whitespace.");
        }

        var aliases = attribute.Aliases ?? [];
        var seen = new HashSet<string>(StringComparer.Ordinal) { attribute.Name };
        foreach (var alias in aliases)
        {
            if (!JobMetadataRules.IsValidIdentifier(alias))
            {
                throw new InvalidOperationException(
                    $"[JobName] on {jobType.FullName} has the invalid alias {JobMetadataRules.Quote(alias)}.");
            }

            if (!seen.Add(alias))
            {
                throw new InvalidOperationException(
                    $"[JobName] on {jobType.FullName} lists \"{alias}\" more than once among its name and aliases.");
            }
        }

        return (attribute.Name, aliases.ToArray(), attribute.Display);
    }
}

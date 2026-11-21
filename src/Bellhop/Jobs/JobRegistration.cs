using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Bellhop.Jobs;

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
        MethodInfo? resultGetter,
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
        ResultGetter = resultGetter;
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

    /// <summary>
    /// The Result getter of the Task&lt;TResult&gt; that <see cref="HandleMethod"/> returns, which reads a completed
    /// run's result; null for a job without a result.
    /// </summary>
    public MethodInfo? ResultGetter { get; }

    /// <summary>The name and its aliases: every name a stored job of this type can have.</summary>
    public IEnumerable<string> StoredNames => Aliases.Prepend(Name);

    public JobMetadata AttributeMetadata { get; }
}

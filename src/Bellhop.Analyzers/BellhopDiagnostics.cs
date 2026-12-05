using Microsoft.CodeAnalysis;

namespace Bellhop.Analyzers;

/// <summary>
/// The diagnostics Bellhop reports at build time. Their ids are a public contract: applications suppress and configure
/// them by id, so an id is never reused or renumbered.
/// </summary>
internal static class BellhopDiagnostics
{
    /// <summary>Configures every Bellhop diagnostic at once, as <c>dotnet_analyzer_diagnostic.category-Bellhop.severity</c>.</summary>
    public const string Category = "Bellhop";

    /// <summary>The diagnostics page; each rule's row there has an anchor named by its id.</summary>
    private const string _helpPage = "https://github.com/Dotfinity/bellhop/blob/main/docs/diagnostics.md#";

    public static readonly DiagnosticDescriptor MissingJobName = new(
        "BELLHOP001",
        "Job type has no [JobName]",
        "The job type '{0}' has no [JobName], so its jobs are stored under its type name and renaming the type would orphan them",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A job's stored name is its identity. Without [JobName] it is the type's simple name, so a rename leaves the stored jobs with a name no handler declares. A generic job type cannot be registered at all without one.",
        helpLinkUri: _helpPage + "BELLHOP001");

    public static readonly DiagnosticDescriptor JobWithoutHandler = new(
        "BELLHOP002",
        "Job type has no handler",
        "The job type '{0}' has no handler: no class in this project implements {1}, so its jobs would wait until they are marked unroutable",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Reported only in a project that configures Bellhop (calls AddBellhop, AddJob or AddJobsFromAssemblyContaining). A job type whose handler lives in another project is reported too; suppress the diagnostic there.",
        helpLinkUri: _helpPage + "BELLHOP002",
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public static readonly DiagnosticDescriptor HandlerWithoutRegistration = new(
        "BELLHOP003",
        "Handler's job type is not registered",
        "The handler '{0}' handles '{1}', which no registration in this project adds: call AddJob<{2}, {3}>() or AddJobsFromAssemblyContaining<T>() over this assembly",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Reported only in a project that configures Bellhop, and only when every registration's types are known at build time. A handler registered from another project is reported too; suppress the diagnostic there.",
        helpLinkUri: _helpPage + "BELLHOP003",
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public static readonly DiagnosticDescriptor UnserializablePayload = new(
        "BELLHOP004",
        "Job payload cannot be serialized",
        "The job type '{0}' cannot be serialized by System.Text.Json: {1}",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Judged as the default payload serializer, System.Text.Json with its default options, would write the payload. A converter or serializer the application registers at run time is not seen.",
        helpLinkUri: _helpPage + "BELLHOP004");

    public static readonly DiagnosticDescriptor InvalidSchedule = new(
        "BELLHOP005",
        "Invalid schedule in [Recurring]",
        "The schedule of the recurring job '{0}' is one the host refuses at start: {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The schedule is read by the code the host reads it with at start, compiled into the analyzer, so a schedule reported here fails the start and one that is not passes it.",
        helpLinkUri: _helpPage + "BELLHOP005");
}

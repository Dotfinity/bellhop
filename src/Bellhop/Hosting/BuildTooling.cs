using System.Collections.Frozen;
using System.Reflection;

namespace Bellhop.Hosting;

/// <summary>
/// Recognises build-time tools that run the application's entry point to read its services. OpenAPI document
/// generation (GetDocument.Insider) starts the host, with a server that does nothing, so the node has to tell it
/// apart from a real start; EF Core's design-time tool (ef) stops the host after building it.
/// </summary>
internal sealed class BuildTooling(string? entryAssemblyName)
{
    private static readonly FrozenSet<string> _tools = FrozenSet.Create(StringComparer.Ordinal, "GetDocument.Insider", "ef");

    public static BuildTooling FromEntryAssembly() => new(Assembly.GetEntryAssembly()?.GetName().Name);

    /// <summary>The tool this process is, or null when it is not one.</summary>
    public string? Tool { get; } = entryAssemblyName is not null && _tools.Contains(entryAssemblyName) ? entryAssemblyName : null;
}

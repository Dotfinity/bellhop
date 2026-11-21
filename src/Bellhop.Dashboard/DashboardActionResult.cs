using System.Text.Json;

namespace Bellhop.Dashboard;

/// <summary>What an operate action did: the result the audit log records, and the response's JSON.</summary>
internal sealed record DashboardActionResult(string Logged, Action<Utf8JsonWriter> Write)
{
    /// <summary>The <c>{ "changed": bool }</c> answer of an action that is safe to run twice.</summary>
    public static DashboardActionResult Changed(bool changed, string done, string already) =>
        new(changed ? done : already, writer =>
        {
            writer.WriteStartObject();
            writer.WriteBoolean("changed", changed);
            writer.WriteEndObject();
        });
}

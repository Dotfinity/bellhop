using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Actions;

/// <summary>
/// What an operate action did: the result the audit log records, the response's JSON, and its status: 200 for an action
/// made, 202 for one only requested of another node.
/// </summary>
internal sealed record DashboardActionResult(string Logged, Action<Utf8JsonWriter> Write, int StatusCode = StatusCodes.Status200OK)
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

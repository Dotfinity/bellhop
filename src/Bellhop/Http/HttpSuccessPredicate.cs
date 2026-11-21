using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bellhop.Http;

/// <summary>
/// A rule on an HTTP job's response body, written as JSON: <c>{"path": "$.status", "equals": "ok"}</c> holds when the
/// value at the path equals the text, and <c>{"path": "$.id", "exists": true}</c> when the path is present
/// (<c>false</c>: when it is absent). Exactly one of equals and exists is set. A body that is not JSON never satisfies it.
/// </summary>
/// <remarks>
/// <para>
/// The path is a JSONPath subset: <c>$</c>, then any sequence of <c>.name</c> (letters, digits, <c>_</c> and
/// <c>-</c>), <c>['name']</c> or <c>["name"]</c> (with <c>\\</c> and <c>\'</c> or <c>\"</c> escapes) and <c>[n]</c>, a
/// zero-based array index. Wildcards, filters, slices, recursive descent and negative indexes are not supported, so a
/// path selects at most one value; one outside the subset is refused when the job is created.
/// </para>
/// <para>
/// equals holds for a JSON string equal to the text, ordinally, and for a number, true, false or null whose JSON text
/// is the text (<c>"equals": "200"</c> matches the number 200); an object or an array never equals. exists counts a
/// JSON null as present.
/// </para>
/// </remarks>
public sealed class HttpSuccessPredicate
{
    /// <summary>The JSONPath of the value the rule is about, such as <c>$.status</c> or <c>$.items[0].id</c>.</summary>
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    /// <summary>The text the value must equal; null when the rule is an exists rule. Written as <c>equals</c> in JSON.</summary>
    [JsonPropertyName("equals")]
    public string? EqualTo { get; init; }

    /// <summary>Whether the path must be present (true) or absent (false); null when the rule is an equals rule.</summary>
    [JsonPropertyName("exists")]
    public bool? Exists { get; init; }

    /// <summary>Why the rule cannot be judged, never quoting it; null when it can.</summary>
    internal string? FindProblem()
    {
        if (JsonPathSubset.FindProblem(Path) is { } path)
        {
            return $"The success predicate's path is not valid. {path}";
        }

        return (EqualTo, Exists) switch
        {
            (null, null) => "The success predicate sets neither equals nor exists; set exactly one.",
            ({ }, { }) => "The success predicate sets both equals and exists; set exactly one.",
            _ => null,
        };
    }

    /// <summary>Whether the body satisfies the rule; false for a body that is not JSON. The rule must be valid.</summary>
    internal bool HoldsFor(string body)
    {
        if (!JsonPathSubset.TryParse(Path, out var segments, out _))
        {
            return false;
        }

        JsonDocument document;
        try
        {
            // A byte order mark is not JSON, but a server may still send one.
            document = JsonDocument.Parse(body.AsMemory().TrimStart('﻿'));
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var found = JsonPathSubset.TryFind(document.RootElement, segments, out var value);
            if (Exists is { } exists)
            {
                return found == exists;
            }

            return found && value.ValueKind switch
            {
                JsonValueKind.String => string.Equals(value.GetString(), EqualTo, StringComparison.Ordinal),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null =>
                    string.Equals(value.GetRawText(), EqualTo, StringComparison.Ordinal),
                _ => false,
            };
        }
    }
}

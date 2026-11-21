using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Bellhop.Http;

/// <summary>
/// The JSONPath subset of <see cref="HttpSuccessPredicate"/>: <c>$</c>, then member names and array indexes only, so a
/// path selects at most one value and evaluating it costs one step per segment.
/// </summary>
internal static class JsonPathSubset
{
    public const int MaxLength = 1000;

    public const int MaxSegments = 100;

    /// <summary>One step of a path: a member name, or an array index when <see cref="Name"/> is null.</summary>
    public readonly record struct Segment(string? Name, int Index);

    /// <summary>Why a path is not in the subset, giving a position and never quoting it; null when it is.</summary>
    public static string? FindProblem(string? path) => TryParse(path, out _, out var problem) ? null : problem;

    public static bool TryParse(
        string? path, [NotNullWhen(true)] out IReadOnlyList<Segment>? segments, [NotNullWhen(false)] out string? problem)
    {
        segments = null;
        problem = Parse(path, out var parsed);
        if (problem is not null)
        {
            return false;
        }

        segments = parsed;
        return true;
    }

    /// <summary>Finds the value the path selects; false when the path is absent from the document.</summary>
    public static bool TryFind(JsonElement root, IReadOnlyList<Segment> segments, out JsonElement value)
    {
        value = root;
        foreach (var segment in segments)
        {
            if (segment.Name is { } name)
            {
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var member))
                {
                    return false;
                }

                value = member;
            }
            else
            {
                if (value.ValueKind != JsonValueKind.Array || segment.Index >= value.GetArrayLength())
                {
                    return false;
                }

                value = value[segment.Index];
            }
        }

        return true;
    }

    private static string? Parse(string? path, out List<Segment> segments)
    {
        segments = [];
        if (string.IsNullOrEmpty(path))
        {
            return "The path is empty; it starts with $, such as $.status.";
        }

        if (path.Length > MaxLength)
        {
            return $"The path is {path.Length} characters long; it may be at most {MaxLength}.";
        }

        if (path[0] != '$')
        {
            return "The path does not start with $; write it such as $.status or $['status'].";
        }

        var i = 1;
        while (i < path.Length)
        {
            if (segments.Count == MaxSegments)
            {
                return $"The path has more than {MaxSegments} segments.";
            }

            var problem = path[i] switch
            {
                '.' => ReadDotted(path, ref i, segments),
                '[' => ReadBracketed(path, ref i, segments),
                _ => At(i, "expected . or ["),
            };
            if (problem is not null)
            {
                return problem;
            }
        }

        return null;
    }

    private static string? ReadDotted(string path, ref int i, List<Segment> segments)
    {
        var start = ++i;
        while (i < path.Length && IsNameChar(path[i]))
        {
            i++;
        }

        if (i == start)
        {
            return At(start, "expected a member name of letters, digits, _ or - after the dot; wildcards and recursive descent are not supported");
        }

        segments.Add(new Segment(path[start..i], 0));
        return null;
    }

    private static string? ReadBracketed(string path, ref int i, List<Segment> segments)
    {
        i++;
        if (i >= path.Length)
        {
            return At(i, "expected a quoted name or an index after [");
        }

        var c = path[i];
        if (c is '\'' or '"')
        {
            var name = new StringBuilder();
            i++;
            while (true)
            {
                if (i >= path.Length)
                {
                    return At(i, "the quoted name is not closed");
                }

                var current = path[i];
                if (current == c)
                {
                    i++;
                    break;
                }

                if (current == '\\')
                {
                    if (i + 1 >= path.Length || path[i + 1] is not ('\\' or '\'' or '"'))
                    {
                        return At(i, "only \\\\, \\' and \\\" escapes are supported in a quoted name");
                    }

                    name.Append(path[i + 1]);
                    i += 2;
                    continue;
                }

                name.Append(current);
                i++;
            }

            segments.Add(new Segment(name.ToString(), 0));
        }
        else if (char.IsAsciiDigit(c))
        {
            var start = i;
            while (i < path.Length && char.IsAsciiDigit(path[i]))
            {
                i++;
            }

            if (!int.TryParse(path.AsSpan(start, i - start), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            {
                return At(start, $"the index is larger than {int.MaxValue}");
            }

            segments.Add(new Segment(null, index));
        }
        else
        {
            return At(i, "expected a quoted name or a non-negative index; wildcards, filters, slices and negative indexes are not supported");
        }

        if (i >= path.Length || path[i] != ']')
        {
            return At(i, "expected ]");
        }

        i++;
        return null;
    }

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-';

    private static string At(int position, string expected) =>
        $"The path is not valid at position {position}: {expected}.";
}

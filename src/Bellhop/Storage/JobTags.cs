using System.Collections.ObjectModel;

namespace Bellhop.Storage;

/// <summary>
/// The rules for a job's tags, the same for every source (enqueue options, the [Tag] attribute, enqueue middleware and
/// the running handler) and every store. A tag is one string, <c>key</c> or <c>key:value</c>, compared ordinally.
/// </summary>
internal static class JobTags
{
    /// <summary>What a valid tag is, for the messages that refuse one.</summary>
    public const string Shape =
        "A tag is key or key:value: 1 to 128 characters with at most one ':', a key and a value that are not empty, no " +
        "control character, and no white space at either end or next to the ':'.";

    public static readonly IReadOnlyList<string> None = ReadOnlyCollection<string>.Empty;

    /// <summary>Why a tag cannot be stored, or null when it can. It never quotes the tag, which is application data.</summary>
    public static string? FindProblem(string tag)
    {
        if (NewJob.FindIdentifierProblem(tag, NewJob.MaxTagLength) is { } problem)
        {
            return problem;
        }

        var colon = tag.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return null;
        }

        if (tag.IndexOf(':', colon + 1) >= 0)
        {
            return "The text holds more than one ':'.";
        }

        if (colon == 0 || colon == tag.Length - 1)
        {
            return $"The text has an empty {(colon == 0 ? "key" : "value")} next to its ':'.";
        }

        return char.IsWhiteSpace(tag[colon - 1]) || char.IsWhiteSpace(tag[colon + 1])
            ? "The text has white space next to its ':'."
            : null;
    }

    /// <summary>
    /// The tags as a job keeps them: each checked, each once in the order it was first given, and at most
    /// <see cref="NewJob.MaxTagCount"/> of them.
    /// </summary>
    /// <param name="tags">The tags as given; a tag given twice is kept once.</param>
    /// <param name="kept">The tags to keep; empty when there is a problem.</param>
    /// <returns>Why the tags cannot be kept, naming the index of a bad one but never its text; null when they can.</returns>
    public static string? TryCopy(IEnumerable<string?> tags, out IReadOnlyList<string> kept)
    {
        kept = None;
        var distinct = new List<string>();
        var index = 0;
        foreach (var tag in tags)
        {
            if (tag is null)
            {
                return $"The tag at index {index} is null.";
            }

            if (FindProblem(tag) is { } problem)
            {
                return $"The tag at index {index} is not valid. {problem}";
            }

            if (!distinct.Contains(tag, StringComparer.Ordinal))
            {
                // Stopped at once, so a huge list is never compared against itself.
                if (distinct.Count == NewJob.MaxTagCount)
                {
                    return $"There are more than {NewJob.MaxTagCount} distinct tags; a job carries at most {NewJob.MaxTagCount}.";
                }

                distinct.Add(tag);
            }

            index++;
        }

        kept = distinct.Count == 0 ? None : distinct.AsReadOnly();
        return null;
    }
}

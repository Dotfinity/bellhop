namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>Text a node or a page wrote, cut down to fit one cell of a run's record.</summary>
internal static class Lines
{
    /// <summary>The text's lines, trimmed and joined with spaces.</summary>
    public static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>The text's first line, such as an exception's type and message without its stack trace; "nothing" for none.</summary>
    public static string FirstLine(string? text) => text?.Split('\n')[0].Trim() ?? "nothing";
}

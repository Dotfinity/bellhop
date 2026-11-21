namespace Bellhop.Jobs;

internal static class JobMetadataRules
{
    /// <summary>Names and keys are stored and compared ordinally, so blank or padded ones are refused.</summary>
    public static bool IsValidIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().Length == value.Length;

    public static string Quote(string? value) => value is null ? "null" : $"\"{value}\"";

    /// <summary>Whether a key holds a brace, which only a concurrency key template may, in its placeholders.</summary>
    public static bool HasBrace(string value) => value.AsSpan().IndexOfAny('{', '}') >= 0;
}

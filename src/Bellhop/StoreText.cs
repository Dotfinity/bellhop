namespace Bellhop;

/// <summary>The rules for text that every store must be able to keep and compare exactly.</summary>
internal static class StoreText
{
    /// <summary>
    /// Rejects null, empty, too-long text, a NUL character (PostgreSQL text cannot hold one) and an unpaired surrogate
    /// (it has no UTF-8 form). Blank means empty or only white space.
    /// </summary>
    public static void Validate(string? text, int maxLength, bool allowBlank, string paramName)
    {
        ArgumentNullException.ThrowIfNull(text, paramName);

        if (text.Length == 0 || (!allowBlank && string.IsNullOrWhiteSpace(text)))
        {
            throw new ArgumentException(allowBlank ? "The text is empty." : "The text is empty or white space.", paramName);
        }

        if (text.Length > maxLength)
        {
            throw new ArgumentException($"The text is {text.Length} characters long; at most {maxLength} are allowed.", paramName);
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\0')
            {
                throw new ArgumentException($"The text holds a NUL character at position {i}.", paramName);
            }

            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(c))
            {
                throw new ArgumentException($"The text holds an unpaired surrogate at position {i}.", paramName);
            }
        }
    }
}

using System.Text;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Splits Lua source into tokens, leaving out comments, so the static script checks look at code only: a word in a
/// comment or a string is never taken for a call.
/// </summary>
internal static class LuaLexer
{
    // Longest first, so "~=" is never read as the bitwise "~", nor "..." as "..".
    private static readonly string[] _symbols =
    [
        "...", "..", "==", "~=", "<=", ">=", "//", "::", "<<", ">>",
        "+", "-", "*", "/", "%", "^", "#", "&", "~", "|", "<", ">", "=", "(", ")", "{", "}", "[", "]", ";", ":", ",", ".",
    ];

    /// <exception cref="FormatException">The source has a string or long bracket that does not end, or a character Lua does not know.</exception>
    public static IReadOnlyList<LuaToken> Tokenize(string source)
    {
        var tokens = new List<LuaToken>();
        var line = 1;
        var i = 0;
        while (i < source.Length)
        {
            var c = source[i];
            if (c == '\n')
            {
                line++;
                i++;
            }
            else if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (source.AsSpan(i).StartsWith("--"))
            {
                i += 2;
                if (LongBracketLevel(source, i) is { } level)
                {
                    i = SkipLongBracket(source, i, level, ref line, out _);
                }
                else
                {
                    while (i < source.Length && source[i] != '\n')
                    {
                        i++;
                    }
                }
            }
            else if (c == '[' && LongBracketLevel(source, i) is { } level)
            {
                var start = line;
                i = SkipLongBracket(source, i, level, ref line, out var text);
                tokens.Add(new LuaToken(LuaToken.String, text, start));
            }
            else if (c is '\'' or '"')
            {
                tokens.Add(new LuaToken(LuaToken.String, ReadQuoted(source, ref i, line), line));
            }
            else if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < source.Length && char.IsAsciiDigit(source[i + 1])))
            {
                var start = i;
                while (i < source.Length && (char.IsAsciiLetterOrDigit(source[i]) || source[i] == '.'
                    || (source[i] is '+' or '-' && source[i - 1] is 'e' or 'E' or 'p' or 'P')))
                {
                    i++;
                }

                tokens.Add(new LuaToken(LuaToken.Number, source[start..i], line));
            }
            else if (char.IsAsciiLetter(c) || c == '_')
            {
                var start = i;
                while (i < source.Length && (char.IsAsciiLetterOrDigit(source[i]) || source[i] == '_'))
                {
                    i++;
                }

                tokens.Add(new LuaToken(LuaToken.Name, source[start..i], line));
            }
            else
            {
                var symbol = _symbols.FirstOrDefault(s => source.AsSpan(i).StartsWith(s))
                    ?? throw new FormatException($"Line {line}: '{c}' is not a Lua character.");
                tokens.Add(new LuaToken(LuaToken.Symbol, symbol, line));
                i += symbol.Length;
            }
        }

        return tokens;
    }

    /// <summary>The level of a long bracket opening at <paramref name="at"/> ([[ is 0, [=[ is 1), or null when there is none.</summary>
    private static int? LongBracketLevel(string source, int at)
    {
        if (at >= source.Length || source[at] != '[')
        {
            return null;
        }

        var level = 0;
        var i = at + 1;
        while (i < source.Length && source[i] == '=')
        {
            level++;
            i++;
        }

        return i < source.Length && source[i] == '[' ? level : null;
    }

    private static int SkipLongBracket(string source, int at, int level, ref int line, out string text)
    {
        var open = at + level + 2;
        var close = "]" + new string('=', level) + "]";
        var end = source.IndexOf(close, open, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new FormatException($"Line {line}: a long bracket does not end.");
        }

        text = source[open..end];
        line += text.Count(ch => ch == '\n');
        return end + close.Length;
    }

    private static string ReadQuoted(string source, ref int i, int line)
    {
        var quote = source[i++];
        var text = new StringBuilder();
        while (i < source.Length && source[i] != quote)
        {
            if (source[i] == '\n')
            {
                throw new FormatException($"Line {line}: a string does not end on its line.");
            }

            if (source[i] == '\\' && i + 1 < source.Length)
            {
                i++;
            }

            text.Append(source[i++]);
        }

        if (i >= source.Length)
        {
            throw new FormatException($"Line {line}: a string does not end.");
        }

        i++;
        return text.ToString();
    }
}

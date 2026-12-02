namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The static checks of a script's source: every <c>redis.call</c> and <c>redis.pcall</c> names a command of the
/// baseline as a string literal and none of the features never used (TECH-54, TECH-55), never TIME (TECH-59), gives every
/// key as an element of KEYS (TECH-58), and the source keeps to the common subset of Lua 5.1 and 5.4 (TECH-60).
/// </summary>
internal static class LuaScriptChecks
{
    /// <summary>Names a script never uses: libraries one of the Lua versions or servers lacks, and functions that differ between them.</summary>
    private static readonly HashSet<string> ForbiddenNames = new(StringComparer.Ordinal)
    {
        "bit", "bit32", "cjson", "cmsgpack", "utf8", "unpack", "setfenv", "getfenv", "loadstring", "load", "loadfile", "dofile", "goto",
    };

    /// <summary>Members of a library a script never uses, as library.member.</summary>
    private static readonly HashSet<string> ForbiddenMembers = new(StringComparer.Ordinal)
    {
        "redis.replicate_commands", "redis.setresp", "string.pack", "string.unpack", "string.packsize", "math.tointeger", "math.type",
    };

    /// <summary>Operators only Lua 5.3 and later have: integer division, the bitwise operators, and goto's labels.</summary>
    private static readonly HashSet<string> ForbiddenSymbols = new(StringComparer.Ordinal) { "//", "&", "|", "~", "<<", ">>", "::" };

    /// <summary>Everything the source breaks, each naming the item; empty when it keeps every rule.</summary>
    public static IReadOnlyList<string> Violations(string source)
    {
        IReadOnlyList<LuaToken> tokens;
        try
        {
            tokens = LuaLexer.Tokenize(source);
        }
        catch (FormatException exception)
        {
            return [$"TECH-60: the source cannot be read: {exception.Message}"];
        }

        var violations = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == LuaToken.Symbol && ForbiddenSymbols.Contains(token.Text))
            {
                violations.Add($"TECH-60: line {token.Line} uses '{token.Text}', which Lua 5.1 does not have.");
            }

            if (token.Kind != LuaToken.Name)
            {
                continue;
            }

            var member = i + 2 < tokens.Count && tokens[i + 1].IsSymbol(".") && tokens[i + 2].Kind == LuaToken.Name
                ? $"{token.Text}.{tokens[i + 2].Text}"
                : null;
            if (ForbiddenNames.Contains(token.Text))
            {
                violations.Add($"TECH-60: line {token.Line} uses {token.Text}, outside the common subset of Lua 5.1 and 5.4 and the servers' libraries.");
            }
            else if (member is not null && ForbiddenMembers.Contains(member))
            {
                violations.Add($"TECH-60: line {token.Line} uses {member}, outside the common subset of Lua 5.1 and 5.4 and the servers' libraries.");
            }
            else if (member is "redis.call" or "redis.pcall" && (i == 0 || !tokens[i - 1].IsSymbol(".")))
            {
                violations.AddRange(CheckCall(tokens, i + 3, member));
            }
        }

        return violations;
    }

    /// <summary>The commands the source calls, in order, as their literal names give them (upper case).</summary>
    public static IReadOnlyList<string> Commands(string source)
    {
        var tokens = LuaLexer.Tokenize(source);
        return
        [
            .. Enumerable.Range(0, Math.Max(0, tokens.Count - 4))
                .Where(i => tokens[i].Is(LuaToken.Name, "redis") && tokens[i + 1].IsSymbol(".")
                    && tokens[i + 2].Text is "call" or "pcall" && tokens[i + 3].IsSymbol("(") && tokens[i + 4].Kind == LuaToken.String)
                .Select(i => tokens[i + 4].Text.ToUpperInvariant()),
        ];
    }

    private static IEnumerable<string> CheckCall(IReadOnlyList<LuaToken> tokens, int open, string call)
    {
        var line = tokens[Math.Min(open, tokens.Count - 1)].Line;
        if (open >= tokens.Count || !tokens[open].IsSymbol("("))
        {
            yield return $"TECH-54: line {line} calls {call} other than with an argument list.";
            yield break;
        }

        var arguments = Arguments(tokens, open);
        if (arguments.Count == 0 || arguments[0] is not [{ Kind: LuaToken.String } name])
        {
            yield return $"TECH-54: line {line} calls {call} with a command name that is not a string literal, so the command cannot be checked.";
            yield break;
        }

        var command = name.Text.ToUpperInvariant();
        if (command == "TIME")
        {
            yield return $"TECH-59: line {line} reads TIME; a script takes the call's time from ARGV[1].";
        }
        else if (RecordingChecks.NeverUsed.Contains(command))
        {
            yield return $"TECH-55: line {line} calls {command}, which the store never uses.";
        }
        else if (!RecordingChecks.ScriptCommands.Contains(command))
        {
            yield return $"TECH-54: line {line} calls {command}, which is not a data command of the baseline.";
        }

        if (command == "SET")
        {
            var options = arguments.Skip(3).Where(a => a is [{ Kind: LuaToken.String }]).Select(a => a[0].Text.ToUpperInvariant()).ToList();
            if (!options.Contains("NX") || !options.Contains("PX"))
            {
                yield return $"TECH-54: line {line} calls SET without NX and PX as literals.";
            }
        }

        foreach (var key in KeyArguments(command, arguments))
        {
            if (key is not [{ Kind: LuaToken.Name, Text: "KEYS" }, { Kind: LuaToken.Symbol, Text: "[" }, { Kind: LuaToken.Number or LuaToken.Name }, { Kind: LuaToken.Symbol, Text: "]" }])
            {
                yield return $"TECH-58: line {line} gives {command} the key \"{string.Join(' ', key.Select(t => t.Text))}\", which is not an element of KEYS.";
            }
        }
    }

    /// <summary>The key arguments of a call, by the command's key positions; the command itself is the first argument.</summary>
    private static IEnumerable<IReadOnlyList<LuaToken>> KeyArguments(string command, IReadOnlyList<IReadOnlyList<LuaToken>> arguments) => command switch
    {
        "PUBLISH" => [],
        "LMOVE" or "BLMOVE" => arguments.Skip(1).Take(2),
        "DEL" => arguments.Skip(1),
        _ => arguments.Skip(1).Take(1),
    };

    /// <summary>The arguments between the parenthesis at <paramref name="open"/> and its match, split at the top-level commas.</summary>
    private static List<IReadOnlyList<LuaToken>> Arguments(IReadOnlyList<LuaToken> tokens, int open)
    {
        var arguments = new List<IReadOnlyList<LuaToken>>();
        var current = new List<LuaToken>();
        var depth = 0;
        for (var i = open + 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == LuaToken.Symbol && token.Text is "(" or "{" or "[")
            {
                depth++;
            }
            else if (token.Kind == LuaToken.Symbol && token.Text is ")" or "}" or "]")
            {
                if (depth == 0)
                {
                    break;
                }

                depth--;
            }
            else if (depth == 0 && token.IsSymbol(","))
            {
                arguments.Add(current);
                current = [];
                continue;
            }

            current.Add(token);
        }

        if (current.Count > 0)
        {
            arguments.Add(current);
        }

        return arguments;
    }
}

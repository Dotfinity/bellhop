using System.Globalization;
using System.Text;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// One command as the server's MONITOR reported it: <c>&lt;seconds&gt;.&lt;microseconds&gt; [&lt;db&gt; &lt;client&gt;] "arg" ...</c>,
/// where the client is the connection's address, or <c>lua</c> for a command a script ran. A script's commands follow the
/// EVAL or EVALSHA that ran them, as a script runs atomically.
/// </summary>
/// <param name="Microseconds">When the server received the command, in microseconds since the Unix epoch.</param>
/// <param name="Database">The database the command ran on.</param>
/// <param name="Client">The client's address, or <c>lua</c>.</param>
/// <param name="Bytes">The command and its arguments as the server received them.</param>
internal sealed record MonitorLine(long Microseconds, int Database, string Client, IReadOnlyList<byte[]> Bytes)
{
    private IReadOnlyList<string>? _arguments;

    /// <summary>The command and its arguments, as UTF-8 text, read from <see cref="Bytes"/> when first asked for.</summary>
    public IReadOnlyList<string> Arguments => _arguments ??= [.. Bytes.Select(b => Encoding.UTF8.GetString(b))];

    /// <summary>The command's name in upper case.</summary>
    public string Command => Arguments.Count == 0 ? "" : Arguments[0].ToUpperInvariant();

    /// <summary>The first argument after the command in upper case, for a command with a subcommand (CLIENT SETNAME).</summary>
    public string Subcommand => Arguments.Count < 2 ? "" : Arguments[1].ToUpperInvariant();

    /// <summary>Whether a script ran the command.</summary>
    public bool IsLua => Client == "lua";

    /// <summary>The line as MONITOR wrote it, shortened, for a failure message.</summary>
    public string Text => Format(this);

    /// <summary>
    /// Reads one line of MONITOR's output, with or without the leading <c>+</c> of the reply; null for a line that is not a
    /// command, such as the <c>OK</c> that answers MONITOR itself.
    /// </summary>
    /// <param name="line">The line, each character one byte (Latin-1), without its line ending.</param>
    public static MonitorLine? Parse(string line)
    {
        var text = line.StartsWith('+') ? line[1..] : line;
        var open = text.IndexOf(" [", StringComparison.Ordinal);
        var close = open < 0 ? -1 : text.IndexOf("] ", open, StringComparison.Ordinal);
        if (open < 0 || close < 0 || !TryParseTime(text[..open], out var microseconds))
        {
            return null;
        }

        var source = text[(open + 2)..close];
        var space = source.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0 || !int.TryParse(source[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var database))
        {
            return null;
        }

        var bytes = ParseArguments(text[(close + 2)..]);
        return new MonitorLine(microseconds, database, source[(space + 1)..], bytes);
    }

    /// <summary>A line as MONITOR would write it, for canned recordings in the checks' own tests.</summary>
    public static MonitorLine Of(long microseconds, string client, params string[] arguments) =>
        new(microseconds, 0, client, [.. arguments.Select(Encoding.UTF8.GetBytes)]);

    /// <summary>The same command on another database.</summary>
    public MonitorLine OnDatabase(int database) => this with { Database = database };

    private static bool TryParseTime(string text, out long microseconds)
    {
        microseconds = 0;
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        return dot > 0
            && long.TryParse(text[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && text.Length - dot - 1 == 6
            && long.TryParse(text[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var fraction)
            && (microseconds = (seconds * 1_000_000) + fraction) > 0;
    }

    // MONITOR quotes every argument and escapes \ " \n \r \t \a \b, and any other byte that is not printable as \xHH.
    private static List<byte[]> ParseArguments(string text)
    {
        var arguments = new List<byte[]>();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == ' ')
            {
                i++;
                continue;
            }

            var current = new List<byte>();
            if (text[i] != '"')
            {
                // A bare word, as some servers write a redacted argument.
                while (i < text.Length && text[i] != ' ')
                {
                    current.Add((byte)text[i++]);
                }

                arguments.Add([.. current]);
                continue;
            }

            i++;
            while (i < text.Length && text[i] != '"')
            {
                var c = text[i++];
                if (c != '\\' || i >= text.Length)
                {
                    current.Add((byte)c);
                    continue;
                }

                var escaped = text[i++];
                switch (escaped)
                {
                    case 'n': current.Add((byte)'\n'); break;
                    case 'r': current.Add((byte)'\r'); break;
                    case 't': current.Add((byte)'\t'); break;
                    case 'a': current.Add(7); break;
                    case 'b': current.Add(8); break;
                    case 'x' when i + 1 < text.Length:
                        current.Add(byte.Parse(text.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        i += 2;
                        break;
                    default: current.Add((byte)escaped); break;
                }
            }

            i++;
            arguments.Add([.. current]);
        }

        return arguments;
    }

    private static string Format(MonitorLine line)
    {
        var arguments = string.Join(' ', line.Arguments.Select(a => a.Length > 60 ? $"\"{a[..60].ReplaceLineEndings(" ")}...\"" : $"\"{a}\""));
        var seconds = (line.Microseconds / 1_000_000).ToString(CultureInfo.InvariantCulture);
        var fraction = (line.Microseconds % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        return $"{seconds}.{fraction} [{line.Database} {line.Client}] {arguments}";
    }
}

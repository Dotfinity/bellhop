namespace Bellhop.Redis.Server;

/// <summary>Reads the reply of INFO, lines of <c>field:value</c> under <c># Section</c> headers, into its fields.</summary>
internal static class RedisInfo
{
    /// <summary>The fields of every section, by name, ignoring case; an empty map for null.</summary>
    public static IReadOnlyDictionary<string, string> Parse(string? reply)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (reply is null)
        {
            return fields;
        }

        foreach (var raw in reply.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (line.Length == 0 || line[0] == '#' || colon <= 0)
            {
                continue;
            }

            fields[line[..colon]] = line[(colon + 1)..];
        }

        return fields;
    }
}

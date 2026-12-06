using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// Every API key a dashboard of this suite created, with its hash, and every basic-authentication password a test signed
/// in with, with its hash, for the secret scan: <see cref="TestApp"/> adds each key its create answer shows and scans
/// every other response, and at its end every log entry, for all of them, the hashes included. Only the create answer
/// that shows a key may hold it; no answer may hold a password or any part of its hash. A finding fails the run as a
/// canary does.
/// </summary>
/// <remarks>Suite-wide, like <see cref="SecretScan.Findings"/>: a key leaking into another test's host is a leak too.</remarks>
internal static class ApiKeySecrets
{
    private static readonly ConcurrentDictionary<string, string> _keys = new(StringComparer.Ordinal);

    // Each secret with what it is, for the finding: a password, a hash, or a hash's salt or derived bytes.
    private static readonly ConcurrentDictionary<string, string> _passwords = new(StringComparer.Ordinal);

    /// <summary>The SHA-256 of the key's text as lowercase hexadecimal, computed here, apart from the dashboard's code.</summary>
    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(key)));

    public static void Add(string key) => _keys.TryAdd(key, Hash(key));

    /// <summary>Adds a password a test signs in with, or configures as a user's PasswordHash.</summary>
    public static void AddPassword(string password, string whose) => _passwords.TryAdd(password, $"the password {whose}");

    /// <summary>
    /// Adds a configured PasswordHash, and where it has the form <c>$scheme$params$salt$hash</c> its salt and derived parts,
    /// which no message may quote either.
    /// </summary>
    public static void AddPasswordHash(string hash, string whose)
    {
        _passwords.TryAdd(hash, $"the password hash {whose}");
        var parts = hash.Split('$');
        if (parts.Length >= 5)
        {
            _passwords.TryAdd(parts[^2], $"the salt of the password hash {whose}");
            _passwords.TryAdd(parts[^1], $"the derived part of the password hash {whose}");
        }
    }

    /// <summary>The known keys and hashes <paramref name="text"/> holds, but <paramref name="shown"/>, the key it may show.</summary>
    public static IReadOnlyList<string> Find(string? text, string? shown = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var found = new List<string>();
        foreach (var (key, hash) in _keys)
        {
            if (key != shown && text.Contains(key, StringComparison.OrdinalIgnoreCase))
            {
                found.Add("the API key " + key);
            }

            if (text.Contains(hash, StringComparison.OrdinalIgnoreCase))
            {
                found.Add("the hash of the API key " + key);
            }
        }

        found.AddRange(_passwords.Where(p => text.Contains(p.Key, StringComparison.Ordinal)).Select(p => p.Value));

        return found;
    }

    /// <summary>Records a finding for each known key or hash in <paramref name="text"/> but <paramref name="shown"/>.</summary>
    public static void Scan(string? text, string source, string? shown = null)
    {
        foreach (var found in Find(text, shown))
        {
            SecretScan.Findings.Enqueue($"{source} contains {found}: {text}");
        }
    }

    /// <summary>Scans each entry's message, structured values and exception.</summary>
    public static void Scan(IEnumerable<LogEntry> entries)
    {
        foreach (var entry in entries)
        {
            Scan(Text(entry), $"The log entry {entry.EventId.Id} {entry.EventId.Name} of {entry.Category}");
        }
    }

    /// <summary>Everything a log entry holds as text.</summary>
    public static string Text(LogEntry entry) =>
        string.Join(
            '\n',
            new[] { entry.Message, entry.Exception?.ToString() }
                .Concat((entry.State ?? new Dictionary<string, object?>()).Values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))));
}

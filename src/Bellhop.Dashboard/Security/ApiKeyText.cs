using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Bellhop.Dashboard.Security;

/// <summary>
/// A dashboard API key's text, "bellhop_" followed by 64 lowercase hexadecimal digits, and its SHA-256 hash, the only
/// form of it the store keeps. A key is never logged, answered (except when it is created) or put in an exception.
/// </summary>
internal static class ApiKeyText
{
    /// <summary>The request header a script presents its key in.</summary>
    public const string HeaderName = "Bellhop-Api-Key";

    /// <summary>Tells a Bellhop key apart in a script's configuration and in secret scanners; it adds no entropy.</summary>
    public const string Prefix = "bellhop_";

    // 256 bits from a CSPRNG, all of them in the text: keys are never locked out, so guessing one must be infeasible on
    // entropy alone.
    private const int _randomByteCount = 32;

    // The prefix's 8 characters and two hexadecimal digits per random byte.
    private const int _keyLength = 8 + (2 * _randomByteCount);

    /// <summary>A new key: <see cref="_randomByteCount"/> bytes from <see cref="RandomNumberGenerator"/>, as hexadecimal digits.</summary>
    public static string Generate()
    {
        Span<byte> random = stackalloc byte[_randomByteCount];
        try
        {
            RandomNumberGenerator.Fill(random);
            return Prefix + Convert.ToHexStringLower(random);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(random);
        }
    }

    /// <summary>Whether <paramref name="text"/> has the form of a key; anything else is refused without reading the store.</summary>
    public static bool IsKeyForm(string text)
    {
        if (text.Length != _keyLength || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var c in text.AsSpan(Prefix.Length))
        {
            if (!char.IsAsciiHexDigitLower(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The SHA-256 hash of the key's text as 64 lowercase hexadecimal digits. Unsalted and fast on purpose: the key holds
    /// 256 random bits, so no dictionary or brute force reaches it, and a deterministic hash can be looked up by index.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not in the form of a key; the message never quotes it.</exception>
    public static string Hash(string key)
    {
        if (!IsKeyForm(key))
        {
            throw new ArgumentException("The text is not in the form of a dashboard API key.", nameof(key));
        }

        Span<byte> text = stackalloc byte[_keyLength];
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        try
        {
            Encoding.ASCII.GetBytes(key, text);
            SHA256.HashData(text, hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(text);
        }
    }

    /// <summary>
    /// Whether the hash a store returned is <paramref name="computed"/>, compared in constant time over the decoded
    /// bytes. The store already matched it; this keeps a store that matched loosely from letting another key in.
    /// </summary>
    public static bool HashesMatch(string stored, string computed)
    {
        Span<byte> storedBytes = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> computedBytes = stackalloc byte[SHA256.HashSizeInBytes];
        return TryDecode(stored, storedBytes)
            && TryDecode(computed, computedBytes)
            && CryptographicOperations.FixedTimeEquals(storedBytes, computedBytes);
    }

    private static bool TryDecode(string hex, Span<byte> bytes) =>
        hex.Length == bytes.Length * 2
        && Convert.FromHexString(hex, bytes, out _, out var written) == OperationStatus.Done
        && written == bytes.Length;
}

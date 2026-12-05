using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Bellhop.Dashboard.Security;

/// <summary>
/// Makes the password hashes that the dashboard's basic authentication reads from each configured user's
/// <c>PasswordHash</c>: salted PBKDF2-HMAC-SHA256, computed with the BCL's
/// <see cref="Rfc2898DeriveBytes.Pbkdf2(ReadOnlySpan{byte}, ReadOnlySpan{byte}, Span{byte}, int, HashAlgorithmName)"/>.
/// </summary>
/// <remarks>
/// A hash is the text <c>$pbkdf2-sha256$i=600000$&lt;salt&gt;$&lt;hash&gt;</c>: the iteration count, a random 16-byte salt
/// and the 32 derived bytes, both in standard Base64 without padding. The dashboard accepts this form only, with 600,000
/// to 10,000,000 iterations and a salt of 16 to 64 bytes; a plain-text password, or a hash of any other kind, fails the
/// host's start.
/// </remarks>
/// <example>
/// A one-line program that reads the password from its input and writes the hash:
/// <code>Console.WriteLine(Bellhop.Dashboard.Security.DashboardPasswordHash.Create(Console.ReadLine()!));</code>
/// </example>
public static class DashboardPasswordHash
{
    /// <summary>
    /// The iteration count <see cref="Create"/> uses, and the fewest the dashboard accepts: OWASP's recommendation for
    /// PBKDF2-HMAC-SHA256.
    /// </summary>
    /// <remarks>A property, not a constant, so a release that raises it raises it for callers built against an older one.</remarks>
    public static int Iterations { get; } = 600_000;

    /// <summary>The most bytes of a Basic sign-in's decoded user name, colon and password the dashboard reads.</summary>
    internal const int MaxCredentialBytes = 1024;

    /// <summary>
    /// The longest password <see cref="Create"/> takes, in bytes of UTF-8: with any user's name and a colon it still fits
    /// in the <see cref="MaxCredentialBytes"/> the dashboard reads of a sign-in.
    /// </summary>
    internal const int MaxPasswordBytes = 512;

    // Every sign-in costs one derivation, so a hash that asks for more would let configuration slow each one without bound.
    internal const int MaxIterations = 10_000_000;

    internal const int SaltBytes = 16;
    internal const int MaxSaltBytes = 64;
    internal const int HashBytes = 32;

    private const string _prefix = "$pbkdf2-sha256$i=";
    private const string _form = "$pbkdf2-sha256$i=<iterations>$<salt>$<hash>";

    private static readonly SearchValues<char> _base64Characters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/");

    /// <summary>
    /// Hashes <paramref name="password"/> with a new random salt, so hashing it twice gives two different hashes, each of
    /// which verifies.
    /// </summary>
    /// <param name="password">The password; white space counts like any other character.</param>
    /// <returns>The hash, starting <c>$pbkdf2-sha256$</c>, to put in the user's <c>PasswordHash</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="password"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="password"/> is empty, holds an unpaired surrogate, or is longer than 512 bytes of UTF-8.
    /// </exception>
    public static string Create(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        // Strict, so that a string with an unpaired surrogate cannot hash to the same bytes as another password. Made for
        // each call: an Encoding held in a static field is state every Bellhop instance in the process would share.
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        int length;
        try
        {
            length = strictUtf8.GetByteCount(password);
        }
        catch (EncoderFallbackException)
        {
#pragma warning disable MA0054 // The caught exception's message would show the password.
            throw new ArgumentException("The password holds an unpaired surrogate, which no sign-in can send.", nameof(password));
#pragma warning restore MA0054
        }

        if (length > MaxPasswordBytes)
        {
            throw new ArgumentException(
                $"The password has {length} bytes of UTF-8; the dashboard takes at most {MaxPasswordBytes}.", nameof(password));
        }

        var bytes = ArrayPool<byte>.Shared.Rent(length);
        Span<byte> salt = stackalloc byte[SaltBytes];
        Span<byte> hash = stackalloc byte[HashBytes];
        try
        {
            var written = strictUtf8.GetBytes(password, bytes);
            RandomNumberGenerator.Fill(salt);
            Rfc2898DeriveBytes.Pbkdf2(bytes.AsSpan(0, written), salt, hash, Iterations, HashAlgorithmName.SHA256);
            return string.Create(CultureInfo.InvariantCulture, $"{_prefix}{Iterations}${ToBase64(salt)}${ToBase64(hash)}");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes.AsSpan(0, length));
            ArrayPool<byte>.Shared.Return(bytes);
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    /// <summary>
    /// Reads a configured hash strictly; anything else is not a supported salted hash. <paramref name="problem"/> says why
    /// and never quotes the text, which may be a password.
    /// </summary>
    internal static bool TryParse(string text, [NotNullWhen(true)] out StoredPasswordHash? hash, [NotNullWhen(false)] out string? problem)
    {
        hash = null;
        problem = FindProblem(text, out var iterations, out var salt, out var derived);
        if (problem is not null)
        {
            return false;
        }

        hash = new StoredPasswordHash(iterations, salt!, derived!);
        return true;
    }

    /// <summary>
    /// Whether <paramref name="password"/>, as UTF-8, derives <paramref name="stored"/>'s hash, compared in constant time.
    /// </summary>
    internal static bool Verify(ReadOnlySpan<byte> password, StoredPasswordHash stored)
    {
        Span<byte> derived = stackalloc byte[HashBytes];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(password, stored.Salt, derived, stored.Iterations, HashAlgorithmName.SHA256);
            return CryptographicOperations.FixedTimeEquals(derived, stored.Hash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    /// <summary>
    /// Spends what <paramref name="iterations"/> more iterations of a verification cost and throws the result away, so that
    /// a sign-in that verifies against fewer iterations, or none, takes as long as the slowest.
    /// </summary>
    internal static void Spend(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int iterations)
    {
        if (iterations <= 0)
        {
            return;
        }

        Span<byte> derived = stackalloc byte[HashBytes];
        Rfc2898DeriveBytes.Pbkdf2(password, salt, derived, iterations, HashAlgorithmName.SHA256);
        CryptographicOperations.ZeroMemory(derived);
    }

    private static string? FindProblem(string text, out int iterations, out byte[]? salt, out byte[]? hash)
    {
        iterations = 0;
        salt = null;
        hash = null;
        if (!text.StartsWith(_prefix, StringComparison.Ordinal))
        {
            return text.StartsWith("$argon2", StringComparison.Ordinal) ? "it is an Argon2 hash, which the dashboard does not support"
                : text.StartsWith("$pbkdf2$", StringComparison.Ordinal) || text.StartsWith("$pbkdf2-sha1$", StringComparison.Ordinal)
                    ? "it is a PBKDF2-HMAC-SHA1 hash, which the dashboard does not support"
                : text.StartsWith('$') ? $"it is not in the form {_form}"
                : $"it is not in the form {_form}; it may be the password itself, in plain text";
        }

        var parts = text.Split('$');
        if (parts.Length != 5)
        {
            return $"it is not in the form {_form}";
        }

        var count = parts[2].AsSpan("i=".Length);
        if (count.Length == 0 || count[0] == '0' || count.ContainsAnyExceptInRange('0', '9'))
        {
            return "its iteration count is not a decimal number without a sign or leading zeros";
        }

        if (count.Length > 8 || (iterations = int.Parse(count, NumberStyles.None, CultureInfo.InvariantCulture)) > MaxIterations)
        {
            iterations = 0;
            return $"it has more than {MaxIterations:N0} iterations, which would make every sign-in slow";
        }

        if (iterations < Iterations)
        {
            return $"it has fewer than {Iterations:N0} iterations";
        }

        if (!TryFromBase64(parts[3], out salt) || salt.Length is < SaltBytes or > MaxSaltBytes)
        {
            return $"its salt is not {SaltBytes} to {MaxSaltBytes} bytes in Base64 without padding";
        }

        if (!TryFromBase64(parts[4], out hash) || hash.Length != HashBytes)
        {
            return $"its hash is not {HashBytes} bytes in Base64 without padding";
        }

        return null;
    }

    private static string ToBase64(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=');

    // Standard Base64 without padding, and nothing else: no white space, no URL-safe characters.
    private static bool TryFromBase64(string text, [NotNullWhen(true)] out byte[]? bytes)
    {
        bytes = null;
        if (text.Length == 0 || text.Length % 4 == 1 || text.AsSpan().ContainsAnyExcept(_base64Characters))
        {
            return false;
        }

        var padded = text.PadRight(text.Length + ((4 - (text.Length % 4)) % 4), '=');
        var buffer = new byte[padded.Length / 4 * 3];
        if (!Convert.TryFromBase64String(padded, buffer, out var written))
        {
            return false;
        }

        bytes = buffer.AsSpan(0, written).ToArray();
        return true;
    }
}

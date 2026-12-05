using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using Microsoft.Extensions.Primitives;

namespace Bellhop.Dashboard.Security;

/// <summary>
/// The user name and password of one request's Basic Authorization header (RFC 7617). The password stays bytes of UTF-8
/// in a pooled buffer, never a string, and is zeroed when this is disposed.
/// </summary>
internal sealed class BasicAuthCredentials : IDisposable
{
    // Longer user-ids than any configured name can have are still read, so that they count as failures, up to this.
    private const int _maxNameBytes = 256;

    private const string _scheme = "Basic";

    private static readonly SearchValues<char> _base64Characters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=");

    private readonly int _passwordStart;
    private readonly int _end;
    private byte[]? _buffer;

    private BasicAuthCredentials(string name, byte[] buffer, int passwordStart, int end)
    {
        Name = name;
        _buffer = buffer;
        _passwordStart = passwordStart;
        _end = end;
    }

    /// <summary>The user name as sent; text a client chose, so never logged unless it is a configured user's.</summary>
    public string Name { get; }

    /// <summary>The password as bytes of UTF-8.</summary>
    public ReadOnlySpan<byte> Password => _buffer is { } buffer
        ? buffer.AsSpan(_passwordStart, _end - _passwordStart)
        : throw new ObjectDisposedException(nameof(BasicAuthCredentials));

    /// <summary>
    /// Reads the request's Authorization header: null with <paramref name="malformed"/> false where it sends no Basic
    /// credentials, null with it true where it sends Basic credentials that cannot be read.
    /// </summary>
    public static BasicAuthCredentials? Read(StringValues authorization, out bool malformed)
    {
        malformed = false;
        if (authorization.Count == 0)
        {
            return null;
        }

        if (authorization.Count > 1)
        {
            malformed = true;
            return null;
        }

        var value = (authorization[0] ?? string.Empty).AsSpan().Trim(' ');
        var space = value.IndexOf(' ');
        var scheme = space < 0 ? value : value[..space];
        if (!scheme.Equals(_scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        malformed = true;
        var token = space < 0 ? ReadOnlySpan<char>.Empty : value[(space + 1)..].TrimStart(' ');
        if (token.Length == 0 || token.Length % 4 != 0 || token.Length / 4 * 3 > DashboardPasswordHash.MaxCredentialBytes + 2
            || token.ContainsAnyExcept(_base64Characters))
        {
            return null;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(token.Length / 4 * 3);
        var keep = false;
        try
        {
            if (!Convert.TryFromBase64Chars(token, buffer, out var written) || written > DashboardPasswordHash.MaxCredentialBytes)
            {
                return null;
            }

            var decoded = buffer.AsSpan(0, written);
            var colon = decoded.IndexOf((byte)':');
            if (colon is <= 0 or > _maxNameBytes || !Utf8.IsValid(decoded))
            {
                return null;
            }

            malformed = false;
            keep = true;
            return new BasicAuthCredentials(Encoding.UTF8.GetString(decoded[..colon]), buffer, colon + 1, written);
        }
        finally
        {
            if (!keep)
            {
                Release(buffer);
            }
        }
    }

    public void Dispose()
    {
        if (_buffer is { } buffer)
        {
            _buffer = null;
            Release(buffer);
        }
    }

    private static void Release(byte[] buffer)
    {
        CryptographicOperations.ZeroMemory(buffer);
        ArrayPool<byte>.Shared.Return(buffer);
    }
}

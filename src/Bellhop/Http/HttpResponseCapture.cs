using System.Text;

namespace Bellhop.Http;

/// <summary>
/// Reads an HTTP job's response with a hard bound on the body, so a server cannot make a worker buffer more than
/// <see cref="HttpRequestJob.MaxResponseBodySize"/> bytes, and turns it into the masked <see cref="HttpJobResponse"/>.
/// </summary>
internal sealed class HttpResponseCapture
{
    private const int _initialBuffer = 16 * 1024;

    private readonly byte[] _body;
    private readonly Encoding _encoding;

    private HttpResponseCapture(int statusCode, IReadOnlyDictionary<string, string> headers, byte[] body, int length, Encoding encoding)
    {
        StatusCode = statusCode;
        Headers = headers;
        _body = body;
        Length = length;
        _encoding = encoding;
    }

    public int StatusCode { get; }

    /// <summary>The headers, already masked.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>How many body bytes were read: the whole body, or the read limit when it is longer.</summary>
    public int Length { get; }

    /// <summary>
    /// Reads the status, the headers and at most <paramref name="readLimit"/> bytes of the body; a body that reaches the
    /// limit may be longer.
    /// </summary>
    public static async Task<HttpResponseCapture> ReadAsync(
        HttpResponseMessage response, int readLimit, IReadOnlySet<string> sensitive, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            var value = MaskLocation(name, string.Join(", ", values));
            headers[name] = HttpJobMasking.IsMasked(name, sensitive) ? HttpJobMasking.Mask
                : headers.TryGetValue(name, out var earlier) ? $"{earlier}, {value}"
                : value;
        }

        var body = new byte[Math.Min(readLimit, _initialBuffer)];
        var length = 0;
        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            while (length < readLimit)
            {
                if (length == body.Length)
                {
                    Array.Resize(ref body, (int)Math.Min(readLimit, body.Length * 2L));
                }

                var read = await stream.ReadAsync(body.AsMemory(length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                length += read;
            }
        }

        return new HttpResponseCapture((int)response.StatusCode, headers, body, length, FindEncoding(response.Content.Headers.ContentType?.CharSet));
    }

    /// <summary>The body as it arrived, up to the read limit, decoded.</summary>
    public string Text() => Decode(Length);

    /// <summary>The response as it is stored: the body cut so its UTF-8 form is at most <paramref name="captureLimit"/> bytes.</summary>
    public HttpJobResponse ToResponse(int captureLimit)
    {
        var decoded = Length > captureLimit ? DecodeCut(captureLimit) : Decode(Length);
        var body = FitUtf8(decoded, captureLimit);
        return new HttpJobResponse
        {
            StatusCode = StatusCode,
            Headers = Headers,
            Body = body,
            BodyTruncated = Length > captureLimit || body.Length < decoded.Length,
        };
    }

    private string Decode(int count) => _encoding.GetString(_body, 0, count);

    // A cut can fall inside a character, whose first bytes are left out rather than decoded as a replacement character.
    private string DecodeCut(int count)
    {
        var chars = new char[_encoding.GetMaxCharCount(count)];
        var decoded = _encoding.GetDecoder().GetChars(_body, 0, count, chars, 0, flush: false);
        return new string(chars, 0, decoded);
    }

    // Decoding can grow the body past the bytes read: an undecodable byte becomes U+FFFD, three bytes in UTF-8, and other
    // charsets decode to wider characters. The longest prefix that fits keeps each surrogate pair whole.
    private static string FitUtf8(string text, int limit)
    {
        var bytes = 0;
        var chars = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > limit)
            {
                break;
            }

            chars += rune.Utf16SequenceLength;
        }

        return chars == text.Length ? text : text[..chars];
    }

    // A server's redirect target can carry user information, which is a credential even when it is not the job's.
    private static string MaskLocation(string name, string value)
    {
        if ((!name.Equals("Location", StringComparison.OrdinalIgnoreCase) && !name.Equals("Content-Location", StringComparison.OrdinalIgnoreCase))
            || !value.Contains('@', StringComparison.Ordinal))
        {
            return value;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var url) ? HttpJobMasking.MaskUserInfo(value, url)
            : value.Contains("//", StringComparison.Ordinal) ? HttpJobMasking.Mask
            : value;
    }

    // Only the encodings .NET has without a provider; any other charset, or none, is read as UTF-8.
    private static Encoding FindEncoding(string? charset)
    {
        if (charset?.Trim('"', ' ') is { Length: > 0 } name)
        {
            try
            {
                return Encoding.GetEncoding(name, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
            }
            catch (ArgumentException)
            {
                // Not an encoding this process knows: UTF-8, as for a response without a charset.
            }
        }

        return Encoding.UTF8;
    }
}

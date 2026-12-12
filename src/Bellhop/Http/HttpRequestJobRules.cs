using System.Buffers;
using System.Collections.Frozen;
using System.Net.Http.Headers;
using Bellhop.Execution;
using Bellhop.Storage;

namespace Bellhop.Http;

/// <summary>
/// What makes an <see cref="HttpRequestJob"/> one Bellhop sends, checked when the job is created and again when it runs,
/// as a stored payload may have been written past the creation check. Problems name the property and a header by its
/// canonical name, never a value from the payload.
/// </summary>
internal static class HttpRequestJobRules
{
    /// <summary>The longest client name, as long as the job parameter keys every store keeps.</summary>
    public const int MaxClientNameLength = 200;

    private static readonly TimeSpan _maxTimeout = TimeSpan.FromDays(1);

    private static readonly FrozenSet<string> _methods =
        FrozenSet.Create(StringComparer.OrdinalIgnoreCase, "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS");

    /// <summary>The headers that carry credentials, which only a named HttpClient registration may add, by canonical name.</summary>
    public static readonly FrozenDictionary<string, string> CredentialHeaders = Canonical("Authorization", "Proxy-Authorization", "Cookie");

    // RFC 9110's tchar: the characters a token, such as a header name, may hold.
    private static readonly SearchValues<char> _tokenCharacters =
        SearchValues.Create("!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    // Each would let a payload change what the request is rather than what it says: Host could reach another virtual
    // host behind an allowed address, and the framing headers belong to the client.
    private static readonly FrozenDictionary<string, string> _controlledHeaders =
        Canonical("Host", "Content-Length", "Transfer-Encoding", "Connection", "Upgrade", "Content-Type");

    // The headers HttpClient sends with the body, so a job sets them only with one.
    private static readonly FrozenDictionary<string, string> _bodyHeaders = Canonical(
        "Allow", "Content-Disposition", "Content-Encoding", "Content-Language", "Content-Location", "Content-MD5", "Content-Range",
        "Expires", "Last-Modified");

    /// <summary>A reason a job is not sent; <see cref="IsCredential"/> marks the credential rule.</summary>
    public sealed record Problem(string Text, bool IsCredential);

    /// <summary>Why the job is not one Bellhop sends; null when it is.</summary>
    public static Problem? Find(HttpRequestJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (FindCredentialProblem(job) is { } credential)
        {
            return new Problem(credential, IsCredential: true);
        }

        var text = FindUrlProblem(job.Url) ?? FindHeaderProblem(job) ?? FindRequestProblem(job) ?? FindResponseProblem(job);
        return text is null ? null : new Problem(text, IsCredential: false);
    }

    // First, so a payload with credentials is refused as such whatever else is wrong with it.
    private static string? FindCredentialProblem(HttpRequestJob job)
    {
        if (job.Url is { IsAbsoluteUri: true, UserInfo.Length: > 0 })
        {
            return "Its Url carries user information, which is a credential. Credentials are never taken from a job's payload: " +
                RegistrationAdvice("set them");
        }

        foreach (var name in job.Headers?.Keys ?? [])
        {
            if (name is not null && CredentialHeaders.TryGetValue(name, out var header))
            {
                return $"It sets the {header} header, which carries credentials. Credentials are never taken from a job's " +
                    $"payload: {RegistrationAdvice("set the header")}";
            }
        }

        return null;
    }

    private static string? FindUrlProblem(Uri? url) =>
        url is null ? "Its Url is not set."
        : !url.IsAbsoluteUri || url.Scheme is not ("http" or "https") ? "Its Url is not an absolute http or https URL."
        : null;

    private static string? FindHeaderProblem(HttpRequestJob job)
    {
        if (job.Headers is null || job.SensitiveHeaders is null)
        {
            return "Its Headers or SensitiveHeaders is null; leave it out, or give an empty one, for none.";
        }

        foreach (var (name, value) in job.Headers)
        {
            if (name is null || !IsToken(name))
            {
                return "A name in its Headers is not a valid HTTP header name.";
            }

            if (_controlledHeaders.TryGetValue(name, out var controlled))
            {
                return controlled == "Content-Type"
                    ? "It sets the Content-Type header in Headers; set ContentType instead."
                    : $"It sets the {controlled} header, which Bellhop and the HttpClient decide; remove it.";
            }

            // The name is a token, so it can be quoted; the value is never. The handler refuses any other character on
            // every attempt, so the job could never be sent.
            if (value is null || !value.All(IsValueCharacter))
            {
                return $"Its header {name} has no value, or a value with a character other than visible ASCII, space and tab, " +
                    "such as a line break, a NUL character or a letter outside ASCII.";
            }

            if (job.Body is null && _bodyHeaders.TryGetValue(name, out var bodyHeader))
            {
                return $"It sets the {bodyHeader} header, which describes a body, but has no Body.";
            }
        }

        foreach (var name in job.SensitiveHeaders)
        {
            if (name is null || !IsToken(name))
            {
                return "A name in its SensitiveHeaders is not a valid HTTP header name.";
            }
        }

        return null;
    }

    private static string? FindRequestProblem(HttpRequestJob job)
    {
        if (job.Method is null || !_methods.Contains(job.Method))
        {
            return "Its Method is not one HTTP jobs send: give GET, HEAD, POST, PUT, PATCH, DELETE or OPTIONS.";
        }

        if (job.ContentType is { } contentType)
        {
            if (job.Body is null)
            {
                return "It sets ContentType but has no Body; set both, or neither.";
            }

            if (contentType.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0 || !MediaTypeHeaderValue.TryParse(contentType, out var mediaType))
            {
                return "Its ContentType is not a valid media type, such as application/json.";
            }

            if (mediaType.CharSet is { } charset && !string.Equals(charset.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))
            {
                return "Its ContentType names a charset other than utf-8, but the body is always sent as UTF-8; leave the charset out or give utf-8.";
            }
        }

        if (job.ClientName is null || NewJob.FindIdentifierProblem(job.ClientName, MaxClientNameLength) is not null)
        {
            return $"Its ClientName is not valid: it must be 1 to {MaxClientNameLength} characters, with no control character " +
                "and no white space at either end.";
        }

        if (job.Timeout <= TimeSpan.Zero || job.Timeout > _maxTimeout)
        {
            return $"Its Timeout is {JobTimeout.Format(job.Timeout)}; it must be greater than zero and at most 1 day.";
        }

        return null;
    }

    private static string? FindResponseProblem(HttpRequestJob job)
    {
        if (job.AcceptedStatusCodes is null)
        {
            return "Its AcceptedStatusCodes is null; leave it out, or give an empty list, to accept any 2xx.";
        }

        foreach (var status in job.AcceptedStatusCodes)
        {
            if (status is < 100 or > 599)
            {
                return $"Its AcceptedStatusCodes holds {status}; each must be a status code from 100 to 599.";
            }
        }

        if (job.ResponseCaptureLimit is < 0 or > HttpRequestJob.MaxResponseBodySize)
        {
            return $"Its ResponseCaptureLimit is {job.ResponseCaptureLimit}; it must be from 0 to {HttpRequestJob.MaxResponseBodySize} bytes.";
        }

        return job.SuccessPredicate?.FindProblem();
    }

    private static string RegistrationAdvice(string what) =>
        $"{what} on a named HttpClient registration (services.AddHttpClient(name)...UseForBellhopHttpJobs()) and reference " +
        $"it with {nameof(HttpRequestJob.ClientName)}.";

    /// <summary>Whether the text is an RFC 9110 token, as a header name is: one or more tchar characters.</summary>
    public static bool IsToken(string text) => text.Length > 0 && !text.AsSpan().ContainsAnyExcept(_tokenCharacters);

    // RFC 9110's field value, without the obsolete octets above ASCII.
    private static bool IsValueCharacter(char c) => c is '\t' or (>= ' ' and <= '~');

    private static FrozenDictionary<string, string> Canonical(params string[] names) =>
        names.ToFrozenDictionary(name => name, name => name, StringComparer.OrdinalIgnoreCase);
}

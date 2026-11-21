namespace Bellhop.Tests.TestSupport;

/// <summary>A request as <see cref="LocalHttpServer"/> read it off the connection.</summary>
/// <param name="Target">The request target as sent, such as <c>/next?x=1</c>.</param>
/// <param name="Headers">The headers by name in any letter case; a repeated header's values joined with ", ".</param>
public sealed record ServerRequest(string Method, string Target, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public string? Host => Headers.GetValueOrDefault("Host");
}

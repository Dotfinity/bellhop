namespace Bellhop;

/// <summary>
/// Reads a header of the request being handled now, so a job created for it can take its correlation id from the header
/// that <see cref="BellhopOptions.CorrelationIdHeader"/> names. Bellhop does not depend on a web framework, so the
/// application supplies this reader.
/// </summary>
/// <remarks>
/// <para>
/// Register it in dependency injection as a singleton: it is resolved from the root service provider on every creating
/// call, and a disposable transient one would be kept until the host stops. It is also called with no current request,
/// for a recurring job's occurrence, for IRecurringJobManager.TriggerAsync and for jobs that background code creates, and
/// must then return null rather than throw. An ASP.NET Core application can adapt IHttpContextAccessor in a few lines:
/// </para>
/// <code>
/// sealed class HttpRequestHeaders(IHttpContextAccessor http) : IRequestHeaders
/// {
///     public string? GetValue(string name) =>
///         http.HttpContext?.Request.Headers.TryGetValue(name, out var value) == true ? value.ToString() : null;
/// }
/// </code>
/// <para>
/// A configured header with no reader registered fails the host's start. An exception the reader throws fails the
/// creating call, and nothing is stored.
/// </para>
/// </remarks>
public interface IRequestHeaders
{
    /// <summary>Reads a header of the current request.</summary>
    /// <param name="name">The header's name, as configured.</param>
    /// <returns>The header's value; null when there is no current request or it has no such header.</returns>
    string? GetValue(string name);
}

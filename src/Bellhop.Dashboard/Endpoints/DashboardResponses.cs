using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>Writes the dashboard's JSON responses with Utf8JsonWriter, which needs no reflection, so trimming keeps it working.</summary>
internal static class DashboardResponses
{
    public const string JsonContentType = "application/json; charset=utf-8";

    public static Task JsonAsync(HttpContext context, Action<Utf8JsonWriter> write, int statusCode = StatusCodes.Status200OK, string contentType = JsonContentType) =>
        JsonAsync(context, Serialize(write), statusCode, contentType);

    /// <summary>Answers with JSON already serialized, such as by <see cref="Serialize"/>.</summary>
    public static Task JsonAsync(HttpContext context, ReadOnlyMemory<byte> json, int statusCode = StatusCodes.Status200OK, string contentType = JsonContentType)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = contentType;
        // What a request may see depends on who sends it.
        context.Response.Headers.CacheControl = "no-store";
        // A browser that sniffs a JSON response as HTML would run what a job's values hold.
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return context.Response.Body.WriteAsync(json, context.RequestAborted).AsTask();
    }

    /// <summary>
    /// Writes the JSON in full before any of it is sent, so a write that throws leaves the response untouched and still
    /// free to answer with a problem.
    /// </summary>
    public static ReadOnlyMemory<byte> Serialize(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        return buffer.WrittenMemory;
    }

    /// <summary>
    /// An RFC 9457 problem; the detail says why and never names a secret. A refused field's messages, when given, are in
    /// <c>errors</c>, by the field's path.
    /// </summary>
    public static Task ProblemAsync(
        HttpContext context, int statusCode, string detail, IReadOnlyDictionary<string, IReadOnlyList<string>>? errors = null) =>
        JsonAsync(
            context,
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("title", ReasonPhrases.GetReasonPhrase(statusCode));
                writer.WriteNumber("status", statusCode);
                writer.WriteString("detail", detail);
                if (errors is not null)
                {
                    writer.WriteStartObject("errors");
                    foreach (var (path, messages) in errors)
                    {
                        writer.WriteStartArray(path);
                        foreach (var message in messages)
                        {
                            writer.WriteStringValue(message);
                        }

                        writer.WriteEndArray();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            },
            statusCode,
            "application/problem+json; charset=utf-8");
}

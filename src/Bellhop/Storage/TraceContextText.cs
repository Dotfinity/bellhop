using System.Diagnostics;
using System.Globalization;

namespace Bellhop.Storage;

/// <summary>
/// A job's trace context as stores keep it: the W3C Trace Context <c>traceparent</c> and <c>tracestate</c> values.
/// </summary>
internal static class TraceContextText
{
    /// <summary>The longest tracestate value W3C Trace Context allows.</summary>
    public const int MaxTraceStateLength = 512;

    private const int _traceParentLength = 55;

    /// <summary>The traceparent and tracestate of a context, or nulls for the default context, which has no trace.</summary>
    public static (string? TraceParent, string? TraceState) Format(ActivityContext context)
    {
        if (context == default)
        {
            return (null, null);
        }

        var flags = ((byte)context.TraceFlags).ToString("x2", CultureInfo.InvariantCulture);
        var traceParent = $"00-{context.TraceId.ToHexString()}-{context.SpanId.ToHexString()}-{flags}";
        return (traceParent, string.IsNullOrEmpty(context.TraceState) ? null : context.TraceState);
    }

    /// <summary>Reads a stored trace context; false, with the default context, when the text is not a valid one.</summary>
    public static bool TryParse(string traceParent, string? traceState, out ActivityContext context)
    {
        if (FindTraceStateProblem(traceState) is null
            && HasSeparators(traceParent)
            && ActivityContext.TryParse(traceParent, traceState, isRemote: true, out context))
        {
            return true;
        }

        context = default;
        return false;
    }

    /// <summary>
    /// The 32 lower-case hex digits of a traceparent's trace-id, or null when there is no traceparent or it is not a
    /// valid one. The tracestate plays no part, so one that is not valid does not hide the trace id.
    /// </summary>
    public static string? FindTraceId(string? traceParent) =>
        traceParent is not null && TryParse(traceParent, null, out var context) ? context.TraceId.ToHexString() : null;

    // ActivityContext.TryParse checks the length, version, ids and flags but not the '-' between them, so it would take
    // any character there, NUL and line breaks included.
    private static bool HasSeparators(string traceParent) =>
        traceParent.Length == _traceParentLength && traceParent[2] == '-' && traceParent[35] == '-' && traceParent[52] == '-';

    /// <summary>Why a tracestate cannot be stored, or null when it can. It never quotes the value.</summary>
    public static string? FindTraceStateProblem(string? traceState)
    {
        if (traceState is null)
        {
            return null;
        }

        if (traceState.Length > MaxTraceStateLength)
        {
            return $"The tracestate is {traceState.Length} characters long; at most {MaxTraceStateLength} are allowed.";
        }

        for (var i = 0; i < traceState.Length; i++)
        {
            if (traceState[i] is < ' ' or > '~')
            {
                return $"The tracestate holds a character outside printable ASCII at position {i}.";
            }
        }

        return null;
    }
}

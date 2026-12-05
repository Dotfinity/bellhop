using System.Collections.Immutable;
using System.Globalization;

namespace Bellhop.Dashboard.Views;

/// <summary>The times the JSON API takes: ISO 8601 with an offset or Z, up to seven fractional digits.</summary>
internal static class IsoTimeText
{
    // A time must say its offset: one without would be read in the server's time zone, which the caller cannot see.
    private static readonly ImmutableArray<string> _offsetTimeFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
        "yyyy-MM-dd'T'HH:mm:sszzz",
        "yyyy-MM-dd'T'HH:mmzzz",
    ];

    private static readonly ImmutableArray<string> _utcTimeFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm'Z'",
    ];

    public static bool TryParse(string text, out DateTimeOffset at) =>
        TryParse(text, _offsetTimeFormats, DateTimeStyles.None, out at)
        || TryParse(text, _utcTimeFormats, DateTimeStyles.AssumeUniversal, out at);

    private static bool TryParse(string text, ImmutableArray<string> formats, DateTimeStyles styles, out DateTimeOffset parsed)
    {
        foreach (var format in formats)
        {
            if (DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture, styles, out parsed))
            {
                return true;
            }
        }

        parsed = default;
        return false;
    }
}

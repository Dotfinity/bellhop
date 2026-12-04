using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Views;

/// <summary>Each captured line's level name in the JSON API, a contract: camel case, written without reflection.</summary>
internal static class LogLevelText
{
    /// <exception cref="ArgumentOutOfRangeException"><see cref="LogLevel.None"/>, which no line has, or a value that is no member.</exception>
    public static string ToText(LogLevel level) => level switch
    {
        LogLevel.Trace => "trace",
        LogLevel.Debug => "debug",
        LogLevel.Information => "information",
        LogLevel.Warning => "warning",
        LogLevel.Error => "error",
        LogLevel.Critical => "critical",
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "The dashboard has no name for this log level."),
    };
}

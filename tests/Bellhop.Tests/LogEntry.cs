using Microsoft.Extensions.Logging;

namespace Bellhop.Tests;

public sealed record LogEntry(string Category, LogLevel Level, EventId EventId, string Message, Exception? Exception);

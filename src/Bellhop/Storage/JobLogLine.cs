using System.Collections.ObjectModel;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Bellhop.Storage;

/// <summary>One line a job's handler logged, as the job's captured log keeps it.</summary>
public sealed class JobLogLine
{
    /// <summary>The longest category, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxCategoryLength = 1000;

    /// <summary>The longest property key, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxPropertyKeyLength = 200;

    /// <summary>Gets when the line was written, by the clock of the node that wrote it.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Gets the line's level; never <see cref="LogLevel.None"/>.</summary>
    public required LogLevel Level { get; init; }

    /// <summary>Gets the category of the logger that wrote the line, 1 to <see cref="MaxCategoryLength"/> characters.</summary>
    public required string Category { get; init; }

    /// <summary>Gets the line's formatted message; possibly empty.</summary>
    public required string Message { get; init; }

    /// <summary>
    /// Gets the line's structured properties in the order they were written, each value rendered as text; a value may be
    /// null. Keys are 1 to <see cref="MaxPropertyKeyLength"/> characters and need not be distinct. Empty when it has none.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string?>> Properties { get; init; } = ReadOnlyCollection<KeyValuePair<string, string?>>.Empty;

    /// <summary>Gets the text of the exception the line carried; null when it carried none.</summary>
    public string? Exception { get; init; }

    /// <summary>Gets the attempt that wrote the line, from 1.</summary>
    public required int Attempt { get; init; }

    /// <summary>
    /// Gets what the line counts against a job's log limit: the UTF-8 bytes of its category, message, exception and
    /// property keys and values. Every store counts a line by this alone, so a log holds the same lines on every store.
    /// </summary>
    public long Size
    {
        get
        {
            var size = ByteCount(Category) + ByteCount(Message) + ByteCount(Exception);
            foreach (var (key, value) in Properties ?? [])
            {
                size += ByteCount(key) + ByteCount(value);
            }

            return size;
        }
    }

    /// <summary>
    /// Why no store can keep the line, or null when every store can. Message, exception and property values have no
    /// length limit of their own, since the job's log limit bounds them. It never quotes the line's text.
    /// </summary>
    internal string? FindProblem()
    {
        if (Level == LogLevel.None || !Enum.IsDefined(Level))
        {
            return "The level is not a log level a line can have.";
        }

        if (Attempt < 1)
        {
            return $"The attempt is {Attempt}; attempts count from 1.";
        }

        if (Category is null)
        {
            return "The category is null.";
        }

        if (StoreText.FindProblem(Category, MaxCategoryLength, allowBlank: true) is { } category)
        {
            return $"The category is not valid. {category}";
        }

        if (Message is null)
        {
            return "The message is null.";
        }

        if (FindTextProblem(Message) is { } message)
        {
            return $"The message is not valid. {message}";
        }

        if (Exception is not null && FindTextProblem(Exception) is { } exception)
        {
            return $"The exception is not valid. {exception}";
        }

        if (Properties is null)
        {
            return "The properties are null.";
        }

        for (var i = 0; i < Properties.Count; i++)
        {
            var (key, value) = Properties[i];
            if (key is null)
            {
                return $"The key of property {i} is null.";
            }

            if (StoreText.FindProblem(key, MaxPropertyKeyLength, allowBlank: true) is { } keyProblem)
            {
                return $"The key of property {i} is not valid. {keyProblem}";
            }

            if (value is not null && FindTextProblem(value) is { } valueProblem)
            {
                return $"The value of property {i} is not valid. {valueProblem}";
            }
        }

        return null;
    }

    /// <summary>The rules of <see cref="StoreText"/> for text that may be empty and has no length limit.</summary>
    private static string? FindTextProblem(string text) =>
        text.Length == 0 ? null : StoreText.FindProblem(text, int.MaxValue, allowBlank: true);

    private static long ByteCount(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);
}

using Bellhop.Storage;

namespace Bellhop.Jobs;

/// <summary>The latest progress a job's handler reported through <see cref="JobContext.ReportProgressAsync"/>.</summary>
public sealed class JobProgress
{
    /// <summary>The longest progress message, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxMessageLength = 1000;

    /// <summary>Gets how much of the work was done, from 0 to 1.</summary>
    public required double Fraction { get; init; }

    /// <summary>Gets what the handler said it was doing; null when the report had no message.</summary>
    public string? Message { get; init; }

    /// <summary>Gets the job's attempt when the report was made.</summary>
    public required int Attempt { get; init; }

    /// <summary>Gets when the report was stored, by the store's clock.</summary>
    public required DateTimeOffset ReportedAt { get; init; }

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fraction"/> is NaN, infinite or outside 0 to 1.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="message"/> is longer than <see cref="MaxMessageLength"/>, or holds a NUL character or an unpaired
    /// surrogate. The message never quotes it.
    /// </exception>
    internal static void Validate(double fraction, string? message)
    {
        if (!double.IsFinite(fraction) || fraction is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(fraction), fraction, "Progress is a fraction from 0 to 1.");
        }

        if (message is { Length: > 0 } && StoreText.FindProblem(message, MaxMessageLength, allowBlank: true) is { } problem)
        {
            throw new ArgumentException($"The progress message is not valid. {problem}", nameof(message));
        }
    }
}

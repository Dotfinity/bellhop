namespace Bellhop.Attributes;

/// <summary>
/// Sets how long one execution of a job of this type may run, counted from its claim, before its handler's cancellation
/// token is signalled; without it the job gets <see cref="BellhopOptions.DefaultJobTimeout"/>, 5 minutes by default.
/// </summary>
/// <param name="seconds">The timeout in seconds, from 1 to 2,592,000 (30 days).</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class TimeoutAttribute(int seconds) : Attribute
{
    /// <summary>Gets the timeout in seconds.</summary>
    public int Seconds { get; } = seconds;
}

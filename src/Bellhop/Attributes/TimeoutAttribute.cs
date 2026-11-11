namespace Bellhop.Attributes;

/// <summary>Sets how long one execution of a job of this type may run.</summary>
/// <param name="seconds">The timeout in seconds, at least 1.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class TimeoutAttribute(int seconds) : Attribute
{
    /// <summary>Gets the timeout in seconds.</summary>
    public int Seconds { get; } = seconds;
}

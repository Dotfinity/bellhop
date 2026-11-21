namespace Bellhop.Attributes;

/// <summary>
/// Marks jobs of this type as LongRunning: a worker with a <see cref="BellhopWorkerOptions.LongRunningLimit"/> runs at
/// most that many of them at once, so they cannot take every one of its slots.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class LongRunningAttribute : Attribute
{
}

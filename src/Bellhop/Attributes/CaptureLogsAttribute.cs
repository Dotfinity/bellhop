namespace Bellhop.Attributes;

/// <summary>
/// Turns the capture of log lines on or off for jobs of this type. Capture is on by default for every job type, so
/// <c>[CaptureLogs(false)]</c> is the common use: the lines its handlers write still reach every other logging provider,
/// but none is kept with the job. <see cref="BellhopOptions.CapturedLogLevel"/> set to None turns capture off for every
/// job type, whatever this says. The node that runs the job reads it from its own registration.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class CaptureLogsAttribute(bool capture) : Attribute
{
    /// <summary>Gets whether the log lines of jobs of this type are kept with the job.</summary>
    public bool Capture { get; } = capture;
}

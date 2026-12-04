namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Lets the store's <see cref="ConformanceStore.ClockStepBack"/> pass before a check reads as due what an earlier call made
/// due at once by the store's time, which a clock that steps back in between would put just ahead of the read.
/// </summary>
internal static class StepBackPass
{
    /// <summary>
    /// Passes <paramref name="clockStepBack"/> of the store's time through <paramref name="passTime"/>; nothing when it is
    /// zero, so a store whose clock does not step back is checked exactly. A check reads again what it compares afterwards,
    /// as passing time may move the stored times back.
    /// </summary>
    /// <returns>Whether time passed, so what the check compares must be read again.</returns>
    public static async Task<bool> RunAsync(TimeSpan clockStepBack, Func<TimeSpan, Task> passTime)
    {
        if (clockStepBack <= TimeSpan.Zero)
        {
            return false;
        }

        await passTime(clockStepBack);
        return true;
    }
}

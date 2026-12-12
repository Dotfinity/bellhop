namespace Bellhop;

/// <summary>Helpers for tasks shared by the Bellhop packages.</summary>
internal static class TaskExtensions
{
    /// <summary>
    /// Marks the task's failure as observed when it fails, for a task no one awaits any more, so its exception does not
    /// reach TaskScheduler.UnobservedTaskException.
    /// </summary>
    public static void ObserveFailure(this Task task) =>
        _ = task.ContinueWith(
            static ended => _ = ended.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}

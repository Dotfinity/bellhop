namespace Bellhop.Execution;

/// <summary>The policy used when the application registers none: every failed attempt with attempts left is retried.</summary>
internal sealed class DefaultRetryPolicy : IRetryPolicy
{
    public bool ShouldRetry(RetryContext context) => true;
}

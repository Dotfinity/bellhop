namespace Bellhop.Tests.TestSupport;

/// <summary>How one conformance suite test ended when <see cref="ConformanceRun"/> ran it.</summary>
internal enum ConformanceVerdict
{
    Passed,

    /// <summary>The test skipped itself, as one does for a capability the store does not report.</summary>
    Skipped,

    /// <summary>An assertion or any other exception ended the test.</summary>
    Failed,
}

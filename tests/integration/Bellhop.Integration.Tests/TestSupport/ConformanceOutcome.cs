namespace Bellhop.Tests.TestSupport;

/// <summary>One conformance suite test, with its data row, and how it ended.</summary>
/// <param name="Test">The suite, the test method and the row's arguments, as <c>Suite.Method(arguments)</c>.</param>
/// <param name="Verdict">How it ended.</param>
/// <param name="Error">What ended it, for a failure or a skip.</param>
internal sealed record ConformanceOutcome(string Test, ConformanceVerdict Verdict, Exception? Error)
{
    // Assert.Skip marks its message with this token for the runner, which strips it before reporting.
    private const string _dynamicSkipToken = "$XunitDynamicSkip$";

    /// <summary>The test and, for a failure or a skip, the first line of what ended it.</summary>
    public override string ToString() =>
        Error is null
            ? $"{Test}: {Verdict}"
            : $"{Test}: {Verdict}: {Error.GetType().Name}: {Error.Message.Replace(_dynamicSkipToken, "", StringComparison.Ordinal).Split('\n')[0].Trim()}";
}

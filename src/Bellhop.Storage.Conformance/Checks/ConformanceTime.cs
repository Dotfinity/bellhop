namespace Bellhop.Storage.Conformance.Checks;

/// <summary>The instant the checks start their stores' clocks at; the repository's own test hosts start at it too.</summary>
internal static class ConformanceTime
{
    /// <summary>When every store's clock starts, and the creation time a check uses when it names none.</summary>
    public static readonly DateTimeOffset Start = new(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);
}

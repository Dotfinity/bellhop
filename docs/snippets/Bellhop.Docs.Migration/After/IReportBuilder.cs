namespace Bellhop.Docs.Migration.After;

/// <summary>The application's report service, which the recurring job's handler calls.</summary>
public interface IReportBuilder
{
    /// <summary>Builds the nightly report.</summary>
    /// <param name="ct">Cancels the build.</param>
    /// <returns>A task that completes once the report is built.</returns>
    Task BuildNightlyAsync(CancellationToken ct);
}

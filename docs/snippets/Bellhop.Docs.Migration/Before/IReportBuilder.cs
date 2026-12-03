namespace Bellhop.Docs.Migration.Before;

/// <summary>The application's report service, which the Hangfire recurring job calls.</summary>
public interface IReportBuilder
{
    /// <summary>Builds the nightly report.</summary>
    /// <param name="ct">Cancels the build.</param>
    /// <returns>A task that completes once the report is built.</returns>
    Task BuildNightlyAsync(CancellationToken ct);
}

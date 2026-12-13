using System.Globalization;
using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// The job and batch ids of the SQL stores: the row's id as 19 digits, which sort as the ids do. The Redis store's ids
/// carry a suffix and are not these.
/// </summary>
internal static class SqlStoreIds
{
    private const int _idLength = 19;

    /// <summary>The row id of a job id a SQL store wrote; false for any other id.</summary>
    public static bool TryParse(JobId jobId, out long id)
    {
        id = 0;
        return jobId.Value.Length == _idLength
            && long.TryParse(jobId.Value, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    /// <summary>The row id of a batch id a SQL store wrote; false for any other id.</summary>
    public static bool TryParseBatch(string batchId, out long id)
    {
        id = 0;
        return batchId.Length == _idLength && long.TryParse(batchId, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    /// <summary>A job's id as the store presents it.</summary>
    public static JobId ToJobId(long id) => new(id.ToString("D19", CultureInfo.InvariantCulture));

    /// <summary>A batch's id as the store presents it, formatted as a job's.</summary>
    public static string ToBatchId(long id) => id.ToString("D19", CultureInfo.InvariantCulture);

    /// <summary>The row id of a job the store read, whose id is always one it wrote.</summary>
    /// <exception cref="InvalidOperationException">The id is not one a SQL store writes.</exception>
    public static long ToId(JobId jobId) =>
        TryParse(jobId, out var id) ? id : throw new InvalidOperationException($"The job id {jobId} is not one this store writes.");
}

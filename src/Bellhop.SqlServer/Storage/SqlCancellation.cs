using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Storage;

/// <summary>
/// SqlClient's asynchronous calls, failing as <see cref="Bellhop.Storage.IJobStore"/> documents when their token is
/// cancelled: with <see cref="OperationCanceledException"/>. SqlClient cancels a command SQL Server is running by
/// sending an attention, and then fails the call with a <see cref="SqlException"/> ("Operation cancelled by user", "A
/// severe error occurred on the current command"), or with an <see cref="InvalidOperationException"/> when the cancel
/// left the connection unusable. Npgsql throws <see cref="OperationCanceledException"/> itself, so the PostgreSQL
/// store needs no such step.
/// </summary>
/// <remarks>
/// Every statement the store runs, and every row and result set it reads, goes through these: this project's banned
/// symbols refuse SqlClient's own calls, so a new statement cannot leave a cancellation untranslated. An exception is
/// translated only while the token is cancelled; a failure that comes with no cancel, such as a deadlock's victim or a
/// lost race on a unique index, keeps its own exception and the handling the store gives it. SqlClient begins and commits
/// a transaction synchronously, with the defaults of ADO.NET's base classes, which look at the token only before they
/// start, so those calls need no translation.
/// </remarks>
internal static class SqlCancellation
{
    /// <summary>Opens the connection.</summary>
    public static Task OpenOrCancelAsync(this SqlConnection connection, CancellationToken ct) =>
#pragma warning disable RS0030 // The one call of SqlClient's own, which this wraps.
        TranslateAsync(connection.OpenAsync(ct), ct);
#pragma warning restore RS0030

    /// <summary>Runs the command and opens a reader on its first result set.</summary>
    public static Task<SqlDataReader> ExecuteReaderOrCancelAsync(this SqlCommand command, CancellationToken ct) =>
#pragma warning disable RS0030 // The one call of SqlClient's own, which this wraps.
        TranslateAsync(command.ExecuteReaderAsync(ct), ct);
#pragma warning restore RS0030

    /// <summary>Runs the command and returns the rows it changed.</summary>
    public static Task<int> ExecuteNonQueryOrCancelAsync(this SqlCommand command, CancellationToken ct) =>
#pragma warning disable RS0030 // The one call of SqlClient's own, which this wraps.
        TranslateAsync(command.ExecuteNonQueryAsync(ct), ct);
#pragma warning restore RS0030

    /// <summary>Runs the command and returns the first column of its first row; null when there is none.</summary>
    public static Task<object?> ExecuteScalarOrCancelAsync(this SqlCommand command, CancellationToken ct) =>
#pragma warning disable RS0030 // The one call of SqlClient's own, which this wraps.
        TranslateAsync(command.ExecuteScalarAsync(ct), ct);
#pragma warning restore RS0030

    /// <summary>Moves to the next row of the current result set; false past its last.</summary>
    public static Task<bool> ReadOrCancelAsync(this DbDataReader reader, CancellationToken ct) =>
#pragma warning disable RS0030 // The one call of SqlClient's own, which this wraps.
        TranslateAsync(reader.ReadAsync(ct), ct);
#pragma warning restore RS0030

    /// <summary>Moves to the next result set; false past the last.</summary>
    public static Task<bool> NextResultOrCancelAsync(this DbDataReader reader, CancellationToken ct) =>
#pragma warning disable RS0030 // The one call of SqlClient's own, which this wraps.
        TranslateAsync(reader.NextResultAsync(ct), ct);
#pragma warning restore RS0030

    // A row already read, or a call that did not need the server, completes at once and costs nothing more.
    private static Task TranslateAsync(Task task, CancellationToken ct) => task.IsCompletedSuccessfully ? task : AwaitAsync(task, ct);

    private static Task<T> TranslateAsync<T>(Task<T> task, CancellationToken ct) => task.IsCompletedSuccessfully ? task : AwaitAsync(task, ct);

    private static async Task AwaitAsync(Task task, CancellationToken ct)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception exception) when (IsCancel(exception, ct))
        {
            throw Cancelled(exception, ct);
        }
    }

    private static async Task<T> AwaitAsync<T>(Task<T> task, CancellationToken ct)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (Exception exception) when (IsCancel(exception, ct))
        {
            throw Cancelled(exception, ct);
        }
    }

    private static bool IsCancel(Exception exception, CancellationToken ct) =>
        ct.IsCancellationRequested && exception is SqlException or InvalidOperationException;

    private static OperationCanceledException Cancelled(Exception exception, CancellationToken ct) =>
        new("The call to the SQL Server store was cancelled while SQL Server ran its command.", exception, ct);
}

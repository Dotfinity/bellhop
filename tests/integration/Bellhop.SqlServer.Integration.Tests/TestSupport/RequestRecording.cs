using System.Data;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// The requests the server answers for the sessions of one application name, recorded by an Extended Events session:
/// batches, RPCs (parameterized commands), and the transaction manager's begin, commit, rollback and savepoint requests
/// that SqlClient sends for <c>BeginTransaction</c> and <c>Commit</c>. Each request is one round trip. A pooled
/// connection's reset is left out: the server reports it as a call of sp_reset_connection, but SqlClient sends it as a
/// flag of the next request, not as a request of its own. So are logins.
/// </summary>
/// <remarks>The session is the server's, so it needs ALTER ANY EVENT SESSION; disposing drops it.</remarks>
internal sealed class RequestRecording : IAsyncDisposable
{
    private const string _marker = "SELECT N'bellhop-request-recording-marker'";
    private const string _resetConnection = "exec sp_reset_connection";

    private static readonly string[] _events =
    [
        "sql_batch_completed", "rpc_completed", "begin_tran_completed", "commit_tran_completed",
        "rollback_tran_completed", "save_tran_completed", "promote_tran_completed",
    ];

    private readonly string _adminConnectionString;
    private readonly string _connectionString;
    private readonly string _name;

    private RequestRecording(string adminConnectionString, string connectionString, string name)
    {
        _adminConnectionString = adminConnectionString;
        _connectionString = connectionString;
        _name = name;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Starts recording the requests of <paramref name="connectionString"/>'s application name.</summary>
    /// <param name="adminConnectionString">A login that may create event sessions.</param>
    /// <param name="connectionString">The recorded sessions' connection string, which names their application.</param>
    public static async Task<RequestRecording> StartAsync(string adminConnectionString, string connectionString)
    {
        var application = new SqlConnectionStringBuilder(connectionString).ApplicationName;
        var name = $"bellhop_requests_{Guid.NewGuid():N}";
        var events = string.Join(
            ",\n",
            _events.Select(e => $"ADD EVENT sqlserver.{e} (WHERE sqlserver.client_app_name = N'{application.Replace("'", "''", StringComparison.Ordinal)}')"));
        var recording = new RequestRecording(adminConnectionString, connectionString, name);
        await recording.AdminAsync(
            $"""
            CREATE EVENT SESSION [{name}] ON SERVER
            {events}
            ADD TARGET package0.ring_buffer (SET max_events_limit = 100000)
            WITH (MAX_DISPATCH_LATENCY = 1 SECONDS, EVENT_RETENTION_MODE = NO_EVENT_LOSS);
            ALTER EVENT SESSION [{name}] ON SERVER STATE = START;
            """);
        return recording;
    }

    /// <summary>
    /// The requests recorded so far, in the order they completed (the ring buffer's), as the event's name and its statement: a marker batch is
    /// sent on the recorded application's connection string, and the requests are read once it has been recorded.
    /// </summary>
    /// <remarks>
    /// The marker is sent only once no request of the application runs: SQL Server writes a request's completed event after
    /// it has sent the last of its response, so a caller can hold the response, and the marker can complete, while that
    /// event is still to come, and the request would be read as never made.
    /// </remarks>
    public async Task<IReadOnlyList<(string Event, string Statement)>> ReadAsync()
    {
        await Polling.UntilAsync(async () => await RunningRequestsAsync() == 0, "the recorded application's requests have ended");
        await using (var connection = new SqlConnection(_connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var marker = new SqlCommand(_marker, connection);
            await marker.ExecuteNonQueryAsync(Ct);
        }

        IReadOnlyList<(string Event, string Statement)> requests = [];
        await Polling.UntilAsync(
            async () => (requests = await ReadRecordedAsync()).Any(r => r.Statement == _marker),
            "the marker batch has been recorded",
            TimeSpan.FromSeconds(30));
        return [.. requests.TakeWhile(r => r.Statement != _marker).Where(r => r.Statement != _resetConnection)];
    }

    public async ValueTask DisposeAsync() =>
        await AdminAsync($"IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'{_name}') DROP EVENT SESSION [{_name}] ON SERVER;", CancellationToken.None);

    private async Task<int> RunningRequestsAsync()
    {
        await using var connection = new SqlConnection(_adminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            SELECT COUNT(*) FROM sys.dm_exec_requests AS r
            JOIN sys.dm_exec_sessions AS s ON s.session_id = r.session_id
            WHERE s.program_name = @application
            """,
            connection);
        command.Parameters.Add(new SqlParameter("@application", SqlDbType.NVarChar, 128) { Value = new SqlConnectionStringBuilder(_connectionString).ApplicationName });
        return (int)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<IReadOnlyList<(string Event, string Statement)>> ReadRecordedAsync()
    {
        await using var connection = new SqlConnection(_adminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            SELECT CAST(t.target_data AS nvarchar(max))
            FROM sys.dm_xe_session_targets AS t
            JOIN sys.dm_xe_sessions AS s ON s.address = t.event_session_address
            WHERE s.name = @name AND t.target_name = N'ring_buffer'
            """,
            connection);
        command.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = _name });
        var xml = (string?)await command.ExecuteScalarAsync(Ct) ?? "<RingBufferTarget />";
        return
        [
            .. XDocument.Parse(xml).Root!.Elements("event")
                .Select(e => ((string)e.Attribute("name")!, Field(e, "batch_text") ?? Field(e, "statement") ?? "")),
        ];
    }

    private static string? Field(XElement e, string name) =>
        e.Elements("data").FirstOrDefault(d => (string?)d.Attribute("name") == name)?.Element("value")?.Value;

    private Task AdminAsync(string sql) => AdminAsync(sql, Ct);

    private async Task AdminAsync(string sql, CancellationToken ct)
    {
        await using var connection = new SqlConnection(_adminConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}

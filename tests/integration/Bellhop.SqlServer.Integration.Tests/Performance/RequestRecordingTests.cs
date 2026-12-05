using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.Performance;

/// <summary>
/// The request counter the round-trip and poll tests rely on records a request whose server side ends after its caller
/// moved on: SQL Server fires a request's completed event only once it has sent the last of its response, so the caller can
/// hold the response, and send its next request, before that event is written.
/// </summary>
public sealed class RequestRecordingTests(SqlServerServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-14")]
    [Trait("Req", "NFR-17")]
    public async Task ARequestStillRunningWhenTheRecordingIsRead_IsRecorded()
    {
        await using var db = await server.CreateDatabaseAsync();
        var connectionString = new SqlConnectionStringBuilder(db.ConnectionString) { ApplicationName = $"bellhop-recorded-{Guid.NewGuid():N}" }.ConnectionString;
        await using var recording = await RequestRecording.StartAsync(server.ConnectionString, connectionString);

        // Stands in for a request whose completed event is not yet written when its caller reads the recording.
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand("WAITFOR DELAY '00:00:01'", connection);
        var running = command.ExecuteNonQueryAsync(Ct);
        var session = connection.ServerProcessId;
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<int>($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {session}") > 0,
            "the recorded request runs");

        var requests = await recording.ReadAsync();

        await running;
        requests.Should().ContainSingle().Which.Statement.Should().Contain("WAITFOR");
    }
}

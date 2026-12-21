using System.Data;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.SqlServer.Storage;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.Locking;

/// <summary>
/// A claim of a queue with a concurrency limit, or of a job with a concurrency key, counts the processing jobs of the
/// queue or key passing over the keys other sessions hold in its filtered index, which only a job leaving Processing
/// holds. A write that keeps a processing job processing, held open by a session of the test, holds no such key: the
/// job is still counted, the claim is refused at the limit, and it does not wait for the write.
/// </summary>
public sealed class ProcessingCountLockingStoreTests(SqlServerServer server)
{
    private const string _limited = "limited";
    private const string _key = "one-at-a-time";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> WritesAndLimits
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var write in new[] { "lease renewal", "cancel request", "progress", "tag" })
            {
                data.Add(write, "queue limit");
                data.Add(write, "concurrency key");
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(WritesAndLimits))]
    [Trait("Req", "INV-107")]
    [Trait("Req", "TECH-40")]
    public async Task AWriteKeepingAJobProcessing_StillCountsTheJob_AndHoldsNoClaimOfItsQueueOrKey(string write, string limit)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        NewJob Job() => limit == "queue limit" ? new("PlainJob", "{}", _limited) : new("PlainJob", "{}", _limited, concurrencyKey: _key);
        if (limit == "queue limit")
        {
            (await store.SetQueueConcurrencyLimitAsync(_limited, 1, Ct)).Should().BeTrue();
        }
        else
        {
            (await store.SetConcurrencyKeyMaxAsync(_key, 1, Ct)).Should().BeTrue();
        }

        await store.CreateJobAsync(Job(), "client", Ct);
        var running = (await store.ClaimJobAsync(Claim("node-a"), Ct))!;
        await store.CreateJobAsync(Job(), "client", Ct);

        await using var session = await db.OpenAsync();
        await using var writing = (SqlTransaction)await session.BeginTransactionAsync(Ct);
        await HoldAsync(session, writing, write, running);

        await using var other = db.CreateStore(applicationName: "worker");
        var claim = other.ClaimJobAsync(Claim("node-b"), Ct);
        var holder = session.ServerProcessId;
        await Polling.UntilAsync(
            async () => claim.IsCompleted || (await db.BlockedByAsync(holder)).Count > 0,
            "the claim ends or waits for the write");
        var finished = claim.IsCompleted;
        await writing.RollbackAsync(Ct);

        finished.Should().BeTrue($"a {write} holds no key of the processing jobs' index");
        (await claim).Should().BeNull($"the job under the {write} is still processing, so the {limit} is reached");
    }

    private static JobClaim Claim(string node) => new(node, [_limited], ["PlainJob"], _lease);

    private static async Task HoldAsync(SqlConnection session, SqlTransaction writing, string write, ClaimedJob job)
    {
        var sql = new StoreSql("bellhop");
        await using var command = new SqlCommand(
            write switch
            {
                "lease renewal" => sql.RenewLease,
                "cancel request" => sql.CancelJob,
                "progress" => sql.SetJobProgress,
                _ => sql.AddJobTag,
            },
            session,
            writing);
        var p = command.Parameters;
        p.Add(new SqlParameter("@namespace", SqlDbType.NVarChar, StoreNamespace.MaxLength) { Value = StoreNamespace.Default });
        p.Add(new SqlParameter("@id", SqlDbType.BigInt) { Value = long.Parse(job.Job.Id.Value, CultureInfo.InvariantCulture) });
        switch (write)
        {
            case "lease renewal":
                p.Add(new SqlParameter("@lease_token", SqlDbType.NVarChar, ClaimedJob.MaxLeaseTokenLength) { Value = job.LeaseToken });
                p.Add(new SqlParameter("@lease", SqlDbType.BigInt) { Value = _lease.Ticks });
                break;
            case "cancel request":
                p.Add(new SqlParameter("@node", SqlDbType.NVarChar, JobTransition.MaxNodeLength) { Value = "admin" });
                p.Add(new SqlParameter("@reason", SqlDbType.Int) { Value = (int)JobTransitionReason.Cancelled });
                p.Add(new SqlParameter("@only_state", SqlDbType.Int) { Value = DBNull.Value });
                p.Add(new SqlParameter("@at", SqlDbType.DateTime2) { Value = DBNull.Value });
                break;
            case "progress":
                p.Add(new SqlParameter("@lease_token", SqlDbType.NVarChar, ClaimedJob.MaxLeaseTokenLength) { Value = job.LeaseToken });
                p.Add(new SqlParameter("@fraction", SqlDbType.Float) { Value = 0.5 });
                p.Add(new SqlParameter("@message", SqlDbType.NVarChar, -1) { Value = "halfway" });
                break;
            default:
                p.Add(new SqlParameter("@lease_token", SqlDbType.NVarChar, ClaimedJob.MaxLeaseTokenLength) { Value = job.LeaseToken });
                p.Add(new SqlParameter("@tag", SqlDbType.NVarChar, NewJob.MaxTagLength) { Value = "busy" });
                break;
        }

        await using var reader = await command.ExecuteReaderAsync(Ct);
        do
        {
            while (await reader.ReadAsync(Ct))
            {
            }
        }
        while (await reader.NextResultAsync(Ct));

        reader.RecordsAffected.Should().BeGreaterThan(0, $"the {write} wrote the job's row");
    }
}

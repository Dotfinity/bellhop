using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.SqlServer.Tests.Storage;

/// <summary>
/// Lease tokens compare exactly on SQL Server: its <c>=</c> on text ignores trailing spaces, so a token with a space
/// added after it would otherwise pass for the real one, and a node holding a stale or altered token could finish,
/// renew or release a lease it does not hold.
/// </summary>
public sealed class LeaseTokenStoreTests(SqlServerServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("renew")]
    [InlineData("progress")]
    [InlineData("release")]
    [InlineData("succeed")]
    [InlineData("fail")]
    [InlineData("log")]
    [Trait("Req", "INV-103")]
    [Trait("Req", "TECH-40")]
    public async Task AJobLeaseTokenWithATrailingSpace_IsNotTheJobsToken_SoTheCallChangesNothing(string call)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], TimeSpan.FromMinutes(5)), Ct))!;
        var before = (await store.GetJobAsync(id, Ct))!;
        var altered = claimed.LeaseToken + " ";

        object? outcome = call switch
        {
            "renew" => await store.RenewLeaseAsync(id, altered, TimeSpan.FromHours(1), Ct),
            "progress" => await store.SetJobProgressAsync(id, altered, 0.5, "half", Ct) ? true : null,
            "release" => await store.EndRunAsync(id, altered, "node-a", RunOutcome.HandedBack, Ct) is not null ? true : null,
            "succeed" => await store.EndRunAsync(id, altered, "node-a", RunOutcome.Succeeded(), Ct),
            "fail" => await store.EndRunAsync(id, altered, "node-a", RunOutcome.Failed(new JobFailure("System.Exception", "it failed", "at Somewhere()"), null, JobTransitionReason.Failed), Ct),
            _ => await store.AppendJobLogAsync(id, altered, new JobLogAppend { Lines = [JobLogStoreChecks.Line("a line")], Limit = 64 * 1024 }, Ct)
                is JobLogAppendOutcome.NotHeld ? null : true,
        };

        outcome.Should().BeNull("the token with a space after it holds no lease");
        (await store.GetJobAsync(id, Ct)).Should().BeEquivalentTo(before, "nothing was changed under the altered token");
        (await store.GetJobLogAsync(id, Ct))!.Lines.Should().BeEmpty();
        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull("the real token still holds the lease");
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("   ")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-40")]
    public async Task ANotificationLeaseTokenWithTrailingSpaces_IsNotTheLeasesToken_SoNothingIsRenewedEvaluatedOrReleased(string spaces)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var lease = (await store.TakeNotificationLeaseAsync("node-a", TimeSpan.FromMinutes(5), Ct))!;
        var altered = lease.Token + spaces;

        (await store.RenewNotificationLeaseAsync(altered, TimeSpan.FromHours(1), Ct)).Should().BeNull("the altered token holds no lease");
        (await store.EvaluateNotificationRuleAsync(
                altered,
                new Notifications.NotificationEvaluation
                {
                    Rule = new Notifications.NotificationRule { Name = "dead-letters", Trigger = Notifications.NotificationTrigger.DeadLettered, Channel = "ops" },
                    MaxDeliveriesPerCooldown = 1000,
                    NodeLostAfter = TimeSpan.FromMinutes(5),
                    MaxFirings = 1000,
                },
                Ct))
            .Should().BeNull("an evaluation runs only under the lease");
        (await store.ReleaseNotificationLeaseAsync(altered, Ct)).Should().BeFalse();

        (await store.GetNotificationLeaseAsync(Ct)).Should().Be(lease, "the lease is held as it was");
        (await store.ReleaseNotificationLeaseAsync(lease.Token, Ct)).Should().BeTrue("the real token still holds it");
    }
}

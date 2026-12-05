using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Storage.Conformance;
using static Bellhop.Storage.Conformance.Checks.NotificationEvaluationStoreChecks;

namespace Bellhop.SqlServer.Tests.Storage;

/// <summary>
/// The SQL Server store positions alert events by the rowversion their inserting transaction used, kept in a column of
/// its own: a later update of the event's row moves the row's rowversion, but not the event, so an event recorded before
/// a rule version started is never alerted by that version however its row changes afterwards.
/// </summary>
public sealed class NotificationEventPositionTests(SqlServerServer server)
{
    public static TheoryData<bool> Snapshots => [false, true];

    [Theory]
    [MemberData(nameof(Snapshots))]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-40")]
    public async Task ADeadLetterRecordedBeforeAVersionStarts_WhoseRowsAreUpdatedAfter_IsNotAlertedByIt(bool readCommittedSnapshot)
    {
        await using var s = new ConformanceEvaluationStore(await SqlServerConformanceStore.CreateAsync(server, readCommittedSnapshot: readCommittedSnapshot));
        var lease = await s.LeaseAsync();
        var before = await EvaluationStore.DeadLetterAsync(s.Store);
        await s.StartAsync(lease, DeadLetters());

        // Moves every stored time back with an UPDATE of every row, which gives each row a new rowversion.
        await s.PassTimeAsync(TimeSpan.FromMinutes(1));

        (await s.EvaluateAsync(lease, DeadLetters())).Deliveries.Should().BeEmpty("job {0} was dead-lettered before the version's start", before);
        var after = await EvaluationStore.DeadLetterAsync(s.Store);
        await s.PassTimeAsync(TimeSpan.FromMinutes(1));
        EvaluationStore.Subjects(await s.EvaluateAsync(lease, DeadLetters())).Should().Equal([after.Value], "only the dead-letter after the start is alerted, once");
        (await s.EvaluateAsync(lease, DeadLetters())).Deliveries.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Snapshots))]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "TECH-40")]
    public async Task AFailedAttemptRecordedBeforeAVersionStarts_WhoseRowsAreUpdatedAfter_IsNotAlertedByIt(bool readCommittedSnapshot)
    {
        await using var s = new ConformanceEvaluationStore(await SqlServerConformanceStore.CreateAsync(server, readCommittedSnapshot: readCommittedSnapshot));
        var lease = await s.LeaseAsync();
        var rule = Failures(1);
        var before = await EvaluationStore.CreateAsync(s.Store, EvaluationStore.Job(maxAttempts: 5));
        await s.FailAndRetryAsync(s.Store, before);
        await s.StartAsync(lease, rule);

        await s.PassTimeAsync(TimeSpan.FromMinutes(1));

        (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty("job {0} failed its first attempt before the version's start", before);
        var after = await EvaluationStore.CreateAsync(s.Store, EvaluationStore.Job(maxAttempts: 5));
        await s.FailAndRetryAsync(s.Store, after);
        await s.PassTimeAsync(TimeSpan.FromMinutes(1));
        EvaluationStore.Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal([after.Value], "only the failure after the start is alerted, once");
        (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty();
    }
}

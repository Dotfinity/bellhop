using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// What every <see cref="IRecurringJobManager"/> call shares: its registration, its compare-and-set writes, and how it
/// answers bad arguments, store failures, cancellation and a node that is not running.
/// </summary>
public sealed class RecurringJobManagerTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-21")]
    public void TheCorePackage_DeclaresThePublicInterface_WithOneOrdinaryMethodForEachOperation()
    {
        var type = typeof(IRecurringJobManager);

        (type.IsInterface, type.IsPublic, type.Assembly).Should().Be((true, true, typeof(BellhopBuilder).Assembly));
        type.GetMethods().Select(m => m.Name).Should().BeEquivalentTo(
            nameof(IRecurringJobManager.AddAsync),
            nameof(IRecurringJobManager.AddOrUpdateAsync),
            nameof(IRecurringJobManager.RemoveAsync),
            nameof(IRecurringJobManager.TriggerAsync),
            nameof(IRecurringJobManager.PauseAsync),
            nameof(IRecurringJobManager.ResumeAsync),
            nameof(IRecurringJobManager.ListAsync),
            nameof(IRecurringJobManager.GetNextOccurrencesAsync),
            nameof(IRecurringJobManager.GetLastOutcomeAsync));
        type.GetMethod(nameof(IRecurringJobManager.TriggerAsync))!.GetParameters()
            .Select(p => (p.Name, p.ParameterType, p.IsOptional))
            .Should().Equal(("name", typeof(string), false), ("job", typeof(object), true), ("ct", typeof(CancellationToken), true));
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    [Trait("Req", "REQ-226")]
    public void TriggeringNow_AnswersWithTheOccurrenceAsTheStoreDecidedIt()
    {
        typeof(IRecurringJobManager).GetMethod(nameof(IRecurringJobManager.TriggerAsync))!.ReturnType
            .Should().Be<Task<RecurringOccurrence>>("a skip is an answer, not an exception");
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    public async Task TheLastOutcome_OfAJobWithNoOccurrenceYet_IsNull_AndOfANameNotStored_IsRejectedAsNotFound()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);

        (await op.Manager.GetLastOutcomeAsync("tenant-7-export", Ct)).Should().BeNull();
        (await FluentActions.Awaiting(() => op.Manager.GetLastOutcomeAsync("never-stored", Ct))
            .Should().ThrowAsync<RecurringJobRejectedException>()).Which.Reason.Should().Be(RecurringJobRejection.NotFound);
    }

    public static TheoryData<string> Registrations() => ["AddClient", "AddWorker", "AddClient and AddWorker"];

    [Theory]
    [Trait("Req", "TECH-21")]
    [Trait("Req", "TECH-128")]
    [MemberData(nameof(Registrations))]
    public async Task TheManager_ResolvesFromDI_UnderAddClientAndUnderAddWorker_AndWorksOnceTheNodeRuns(string registration)
    {
        using var host = HostingTesting.Build(bellhop =>
        {
            bellhop.AddJob<PlainJob, PlainJobHandler>();
            _ = registration switch
            {
                "AddClient" => bellhop.AddClient(),
                "AddWorker" => bellhop.AddWorker(),
                _ => bellhop.AddClient().AddWorker(),
            };
        });
        var manager = host.Services.GetRequiredService<IRecurringJobManager>();

        await host.StartAsync(Ct);
        await manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);

        (await manager.ListAsync(Ct)).Select(j => j.Name).Should().Contain("tenant-7-export");
        host.Services.GetRequiredService<IRecurringJobManager>().Should().BeSameAs(manager);
        await host.StopAsync(Ct);
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    public void AddBellhopWithNeitherClientNorWorker_RegistersNoManager()
    {
        using var host = HostingTesting.Build();

        host.Services.GetService<IRecurringJobManager>().Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    public void ATestDoubleRegisteredByTheApplication_StandsInForTheManager()
    {
        var builder = HostingTesting.Builder();
        var fake = new FakeRecurringJobManager();
        builder.Services.AddSingleton<IRecurringJobManager>(fake);
        builder.Services.AddBellhop(bellhop => bellhop.AddClient());

        using var host = builder.Build();

        host.Services.GetRequiredService<IRecurringJobManager>().Should().BeSameAs(fake);
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    public void ATestDouble_CanRefuseACallWithAnyReason_AsTheManagerDoes()
    {
        var constructor = typeof(RecurringJobRejectedException).GetConstructor(
            [typeof(string), typeof(RecurringJobRejection), typeof(RecurringJobOrigin?), typeof(string)]);

        constructor.Should().NotBeNull("application code branches on the reason, so its test doubles must be able to set it");
        var rejection = (RecurringJobRejectedException)constructor!.Invoke(
            ["nightly-cleanup", RecurringJobRejection.Changed, RecurringJobOrigin.Code, "It changed."]);
        (rejection.RecurringJobName, rejection.Reason, rejection.Origin, rejection.Message)
            .Should().Be(("nightly-cleanup", RecurringJobRejection.Changed, (RecurringJobOrigin?)RecurringJobOrigin.Code, "It changed."));
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    public async Task BeforeTheNodeRuns_EveryCallFails_AndStoresNothing()
    {
        var memory = new InMemoryJobStore(new ManualClock(_storeNow));
        await using var node = JobNode.Create(memory);
        var manager = node.Host.Services.GetRequiredService<IRecurringJobManager>();

        foreach (var call in AllCalls(manager, "tenant-7-export"))
        {
            await call.Should().ThrowAsync<InvalidOperationException>();
        }

        (await ((IJobStore)memory).GetRecurringJobsAsync(Ct)).Should().BeEmpty();
    }

    public static TheoryData<string> Writes() => ["edit", "removal", "pause", "resume"];

    [Theory]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-212")]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-213")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-215")]
    [MemberData(nameof(Writes))]
    public async Task AWriteThatLosesToAnotherWrite_ReadsTheJobAgain_AndDecidesAnewOnWhatLanded(string write)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync("tenant-7-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        if (write == "resume")
        {
            await op.Manager.PauseAsync("tenant-7-export", Ct);
        }

        op.StoreClock.Now = At(2026, 11, 10, 14, 20);
        RecurringJobRecord? other = null;
        op.Store.BeforeRecurringWrite = async name =>
        {
            op.Store.BeforeRecurringWrite = null;
            other = await op.Memory.EditDirectlyAsync(name, j => j with { MaxQueuedOccurrences = 2, OverlapPolicy = OverlapPolicy.Queue });
        };
        Func<Task> act = write switch
        {
            "edit" => () => op.Manager.AddOrUpdateAsync<PlainJob>("tenant-7-export", "0 8 * * *", ct: Ct),
            "removal" => () => op.Manager.RemoveAsync("tenant-7-export", Ct),
            "pause" => () => op.Manager.PauseAsync("tenant-7-export", Ct),
            _ => () => op.Manager.ResumeAsync("tenant-7-export", Ct),
        };

        await act.Should().NotThrowAsync();

        var stored = await op.Memory.RecurringAsync("tenant-7-export");
        switch (write)
        {
            case "removal":
                stored.Should().BeNull("read again, the job is still a runtime job that may be removed");
                break;
            case "edit":
                (stored!.Schedule, stored.OverlapPolicy, stored.MaxQueuedOccurrences).Should().Be(
                    ("0 8 * * *", OverlapPolicy.Skip, 1), "the edit, decided anew, stores its own definition over the other write");
                stored.Version.Should().BeGreaterThan(other!.Version);
                break;
            default:
                (stored!.State, stored.OverlapPolicy, stored.MaxQueuedOccurrences).Should().Be(
                    (write == "pause" ? RecurringJobState.Paused : RecurringJobState.Active, OverlapPolicy.Queue, 2),
                    $"the {write}, decided anew, lands on what the other write left");
                break;
        }

        var lost = op.Node.Logged("RecurringWriteLost").Should().ContainSingle().Subject;
        (lost.Level, lost.EventId.Id).Should().Be((LogLevel.Debug, 2106));
    }

    [Theory]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-212")]
    [MemberData(nameof(Writes))]
    public async Task AWriteThatKeepsLosing_GivesUpAfterItsLastAttempt_AsChanged_AndChangesNothing(string write)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync("tenant-7-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        if (write == "resume")
        {
            await op.Manager.PauseAsync("tenant-7-export", Ct);
        }

        RecurringJobRecord? other = null;
        var interleaved = 0;
        op.Store.BeforeRecurringWrite = async name =>
        {
            interleaved++;
            other = await op.Memory.EditDirectlyAsync(name, j => j with { Payload = $"{{\"Tenant\":\"t{interleaved}\",\"Number\":{interleaved}}}" });
        };
        Func<Task> act = write switch
        {
            "edit" => () => op.Manager.AddOrUpdateAsync<PlainJob>("tenant-7-export", "0 8 * * *", ct: Ct),
            "removal" => () => op.Manager.RemoveAsync("tenant-7-export", Ct),
            "pause" => () => op.Manager.PauseAsync("tenant-7-export", Ct),
            _ => () => op.Manager.ResumeAsync("tenant-7-export", Ct),
        };

        var rejection = (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which;

        (rejection.Reason, rejection.RecurringJobName).Should().Be((RecurringJobRejection.Changed, "tenant-7-export"));
        rejection.Message.Should().Contain("changed nothing");
        interleaved.Should().Be(RecurringJobManager.MaxWriteAttempts, "every attempt read the job again and lost once more");
        (await op.Memory.RecurringAsync("tenant-7-export")).Should().Be(other, $"no {write} landed, only the other writes");
        op.Node.Logged("RecurringWriteLost").Should().HaveCount(RecurringJobManager.MaxWriteAttempts);
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-208")]
    public async Task AnAddOrUpdateThatReadNoJob_AndLosesToAnAddOfTheName_IsRejectedAsChanged_AndLeavesTheOtherAdd()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        op.Store.BeforeRecurringWrite = async _ =>
        {
            op.Store.BeforeRecurringWrite = null;
            await op.Manager.AddAsync("tenant-7-export", "30 * * * *", new PlainJob("winner", 1), ct: Ct);
        };

        var act = () => op.Manager.AddOrUpdateAsync("tenant-7-export", "0 * * * *", new PlainJob("loser", 2), ct: Ct);

        (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which.Reason.Should().Be(RecurringJobRejection.Changed);
        (await op.StoredAsync()).Should().ContainSingle().Which.Payload.Should().Be(PayloadOf(new PlainJob("winner", 1)));
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    public async Task AStoreFailure_IsLoggedAndThrown_AndCallingAgainOnceTheStoreAnswersWorks()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var failure = new TimeoutException("The store did not answer.");
        op.Store.RecurringReadFailure = failure;
        op.Store.ClockFailure = failure;
        var calls = AllCalls(op.Manager, "tenant-7-export");

        foreach (var call in calls)
        {
            (await call.Should().ThrowAsync<TimeoutException>()).Which.Should().BeSameAs(failure);
        }

        var logged = op.Node.Logged("RecurringManagementFailed");
        logged.Should().HaveCount(calls.Count)
            .And.AllSatisfy(e => (e.Level, e.EventId.Id, e.Exception).Should().Be((LogLevel.Error, 2116, (Exception?)failure)));
        logged.Select(e => e.Message).Should().Contain(m => m.StartsWith("Bellhop could not add the recurring job \"tenant-7-export\".", StringComparison.Ordinal));

        op.Store.RecurringReadFailure = null;
        op.Store.ClockFailure = null;
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        (await op.StoredAsync()).Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-215")]
    [Trait("Req", "TECH-25")]
    public async Task WhenTheStoresClockCannotBeRead_AResumeFails_AndChangesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", ct: Ct);
        await op.Manager.PauseAsync("tenant-7-export", Ct);
        var stored = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        op.Store.ClockFailure = new TimeoutException("The store did not answer.");

        await FluentActions.Awaiting(() => op.Manager.ResumeAsync("tenant-7-export", Ct)).Should().ThrowAsync<TimeoutException>();

        (await op.Memory.RecurringAsync("tenant-7-export")).Should().Be(stored);
        op.Node.Logged("RecurringManagementFailed").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    public async Task ACancelledCall_Throws_ChangesNothing_AndIsNotLoggedAsAFailure()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>("tenant-8-export", "0 * * * *", ct: Ct);
        var before = await op.StoredAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        foreach (var call in AllCalls(op.Manager, "tenant-8-export", cancelled.Token))
        {
            await call.Should().ThrowAsync<OperationCanceledException>();
        }

        (await op.StoredAsync()).Should().Equal(before);
        op.Node.Logged("RecurringManagementFailed").Should().BeEmpty();
    }

    public static TheoryData<string?> InvalidNames() => new()
    {
        string.Empty,
        " padded",
        "line\nbreak",
        new string('n', NewJob.MaxNameLength + 1),
    };

    [Theory]
    [Trait("Req", "REQ-209")]
    [Trait("Req", "TECH-21")]
    [MemberData(nameof(InvalidNames))]
    public async Task AnInvalidName_IsRejectedByEveryCall_BeforeTheStoreIsTouched(string? name)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var reads = op.Store.RecurringReads;

        foreach (var call in Calls(op.Manager, name!))
        {
            (await call.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("name");
        }

        op.Store.RecurringReads.Should().Be(reads);
        (await op.StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-21")]
    public async Task ANullNameOrSchedule_IsRejected()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        foreach (var call in Calls(op.Manager, null!))
        {
            (await call.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be("name");
        }

        await FluentActions.Awaiting(() => op.Manager.AddAsync<PlainJob>("tenant-7-export", null!, ct: Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => op.Manager.AddOrUpdateAsync<PlainJob>("tenant-7-export", null!, ct: Ct)).Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    [Trait("Req", "REQ-208")]
    public async Task AddingAJobTypeThatIsNotRegistered_FailsNamingTheType_AndStoresNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        (await FluentActions.Awaiting(() => op.Manager.AddAsync("tenant-7-export", "0 * * * *", new SumJob(1, 2), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(nameof(SumJob)).And.Contain("\"tenant-7-export\"");

        (await op.StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-208")]
    public async Task AddingAPayloadLargerThanTheHardLimit_FailsAndStoresNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var tooLarge = new BlobJob(new string('x', (int)new BellhopOptions().PayloadHardLimit));

        await FluentActions.Awaiting(() => op.Manager.AddAsync("tenant-7-export", "0 * * * *", tooLarge, ct: Ct))
            .Should().ThrowAsync<JobPayloadTooLargeException>();

        (await op.StoredAsync()).Should().BeEmpty();
    }

    /// <summary>One call of each operation that names a job, each valid but for the name.</summary>
    private static IReadOnlyList<Func<Task>> Calls(IRecurringJobManager manager, string name, CancellationToken? ct = null)
    {
        var token = ct ?? Ct;
        return
        [
            () => manager.AddAsync<PlainJob>(name, "0 * * * *", ct: token),
            () => manager.AddOrUpdateAsync<PlainJob>(name, "0 * * * *", ct: token),
            () => manager.RemoveAsync(name, token),
            () => manager.PauseAsync(name, token),
            () => manager.ResumeAsync(name, token),
            () => manager.TriggerAsync(name, ct: token),
            () => manager.GetNextOccurrencesAsync(name, 3, token),
            () => manager.GetLastOutcomeAsync(name, token),
        ];
    }

    /// <summary>Every operation: <see cref="Calls"/> and the list.</summary>
    private static IReadOnlyList<Func<Task>> AllCalls(IRecurringJobManager manager, string name, CancellationToken? ct = null) =>
        [.. Calls(manager, name, ct), () => manager.ListAsync(ct ?? Ct)];

    /// <summary>Application code's own stand-in for the manager.</summary>
    private sealed class FakeRecurringJobManager : IRecurringJobManager
    {
        public Task AddAsync<TJob>(string name, string schedule, TJob? job = default, RecurringJobOptions? options = null, CancellationToken ct = default)
            where TJob : notnull => Task.CompletedTask;

        public Task<bool> AddOrUpdateAsync<TJob>(string name, string schedule, TJob? job = default, RecurringJobOptions? options = null, CancellationToken ct = default)
            where TJob : notnull => Task.FromResult(true);

        public Task<bool> RemoveAsync(string name, CancellationToken ct = default) => Task.FromResult(false);

        public Task<bool> PauseAsync(string name, CancellationToken ct = default) => Task.FromResult(false);

        public Task<bool> ResumeAsync(string name, CancellationToken ct = default) => Task.FromResult(false);

        public Task<IReadOnlyList<RecurringJobRecord>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RecurringJobRecord>>([]);

        public Task<RecurringOccurrence> TriggerAsync(string name, object? job = null, CancellationToken ct = default) =>
            Task.FromResult(new RecurringOccurrence
            {
                Id = 1,
                RecurringJobName = name,
                State = RecurringOccurrenceState.Skipped,
                ScheduledFor = DateTimeOffset.UnixEpoch,
                SkipReason = RecurringOccurrenceSkipReason.Overlap,
            });

        public Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string name, int count, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DateTimeOffset>>([]);

        public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string name, CancellationToken ct = default) =>
            Task.FromResult<RecurringJobOutcome?>(null);
    }
}

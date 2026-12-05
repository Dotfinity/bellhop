using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Properties of <see cref="IRecurringJobManager"/> over seeded random sequences of calls across jobs of every origin,
/// interleaved with what the scheduler and starting nodes write. Each seed starts from an empty store.
/// </summary>
public sealed class RecurringManagementProperties
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static readonly string[] _validSchedules =
        ["0 3 * * *", "*/15 * * * *", "30 0 3 * * *", "0 0 1 * *", "0 9 * * 1-5", "@every 00:15:00", "@every 1.00:00:00"];

    private static readonly string[] _invalidSchedules =
        ["0 3 * *", "61 * * * *", "0 3 * * * * *", "@every 15", "@every 00:00:00", "@hourly", "", "not a schedule"];

    private static readonly (TimeMode Mode, string? Zone)[] _validZones =
        [(TimeMode.Utc, null), (TimeMode.Local, "Europe/Berlin"), (TimeMode.Local, "America/New_York"), (TimeMode.Local, "Asia/Kolkata")];

    private static readonly (TimeMode Mode, string? Zone)[] _invalidZones =
        [(TimeMode.Local, null), (TimeMode.Local, " "), (TimeMode.Local, "Mars/Olympus_Mons"), (TimeMode.Utc, "Europe/Berlin")];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private enum Call
    {
        Remove,
        Pause,
        Resume,
        Edit,
        Orphan,
        Restore,
    }

    [Fact]
    [Trait("Req", "INV-206")]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "REQ-213")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-215")]
    public async Task OverRandomCalls_AJobIsRemovedOnlyWhenRuntimeDefinedOrOrphaned_AndACodeDefinedOneIsEditedOnlyWhenMarkedAllowRuntimeOverride()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        string[] names = ["runtime", "code", "code-override", "configuration"];
        var calls = Enum.GetValues<Call>();

        await RandomCases.ForAllAsync(40, async random =>
        {
            await ClearAsync(op);
            op.StoreClock.Now = _storeNow;
            await op.Manager.AddAsync<PlainJob>("runtime", "0 * * * *", ct: Ct);
            await op.Memory.AddDirectlyAsync(Declared("code", _storeNow));
            await op.Memory.AddDirectlyAsync(Declared("code-override", _storeNow, options: new RecurringJobOptions { AllowRuntimeOverride = true }));
            await op.Memory.AddDirectlyAsync(Declared("configuration", _storeNow) with { Origin = RecurringJobOrigin.Configuration });

            for (var step = 0; step < 30; step++)
            {
                op.StoreClock.Now += TimeSpan.FromMinutes(random.Next(0, 90));
                var name = random.Pick(names);
                var call = random.Pick(calls);
                var before = await op.Memory.RecurringAsync(name);
                var because = $"step {step}: {call} of {before?.ToString() ?? name + " (not stored)"}";
                switch (call)
                {
                    case Call.Remove:
                        await CheckRemovalAsync(op, name, before, because);
                        break;
                    case Call.Pause:
                    case Call.Resume:
                        await CheckPauseOrResumeAsync(op, name, before, call == Call.Pause, because);
                        break;
                    case Call.Edit:
                        await CheckEditAsync(op, random, name, before, because);
                        break;
                    case Call.Orphan when before is { Origin: not RecurringJobOrigin.Runtime, State: not RecurringJobState.Orphaned }:
                        await op.Memory.EditDirectlyAsync(name, j => j with { State = RecurringJobState.Orphaned, StateBeforeOrphan = j.State });
                        break;
                    case Call.Restore when before is { State: RecurringJobState.Orphaned }:
                        await op.Memory.EditDirectlyAsync(name, j => j with { State = j.StateBeforeOrphan!.Value, StateBeforeOrphan = null });
                        break;
                }
            }
        });
    }

    [Fact]
    [Trait("Req", "INV-211")]
    [Trait("Req", "REQ-208")]
    public async Task OverRandomAddsRemovalsAndNodeStarts_NoAddEverReplacesOrChangesAStoredJob()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        string[] names = ["nightly-export", "weekly-report", "tenant-7-export"];

        await RandomCases.ForAllAsync(40, async random =>
        {
            await ClearAsync(op);
            for (var step = 0; step < 30; step++)
            {
                op.StoreClock.Now = _storeNow + TimeSpan.FromMinutes(step);
                var name = random.Pick(names);
                var before = await op.StoredAsync();
                var stored = before.SingleOrDefault(j => j.Name == name);
                switch (random.Next(4))
                {
                    case 0:
                        var payload = new PlainJob("tenant", random.Next(1000));
                        var act = () => op.Manager.AddAsync(name, random.Pick(_validSchedules), payload, ct: Ct);
                        if (stored is null)
                        {
                            await act();
                            var added = (await op.Memory.RecurringAsync(name))!;
                            (added.Origin, added.Payload).Should().Be((RecurringJobOrigin.Runtime, PayloadOf(payload)), $"step {step}");
                        }
                        else
                        {
                            (await act.Should().ThrowAsync<RecurringJobRejectedException>($"step {step}: {stored} is stored")).Which.Should().BeEquivalentTo(
                                new { Reason = RecurringJobRejection.NameTaken, Origin = (RecurringJobOrigin?)stored.Origin });
                            (await op.StoredAsync()).Should().Equal(before, $"step {step}: a rejected add changes no stored job");
                        }

                        break;
                    case 1:
                        await RemoveIfAllowedAsync(op, name);
                        break;
                    case 2:
                        // A worker node starts on code that declares some of the names.
                        var declared = names.Where(_ => random.Chance()).Select(n => (n, (ISchedule)Cron.Daily(random.Next(24)), (PlainJob?)null, (RecurringJobOptions?)null));
                        await new Release([.. declared]).Reconciler().ReconcileAtStartAsync(op.Memory, Ct);
                        break;
                    default:
                        if (stored is { Origin: not RecurringJobOrigin.Runtime, State: not RecurringJobState.Orphaned })
                        {
                            await op.Memory.EditDirectlyAsync(name, j => j with { State = RecurringJobState.Orphaned, StateBeforeOrphan = j.State });
                        }

                        break;
                }
            }
        });
    }

    [Fact]
    [Trait("Req", "REQ-209")]
    [Trait("Req", "REQ-208")]
    [Trait("Req", "REQ-212")]
    public async Task OverRandomAddsAndEdits_EveryAcceptedCallLeavesAnEvaluableSchedule_AndEveryRejectedCallLeavesTheStoreUnchanged()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        string[] names = ["a", "b", "c"];

        await RandomCases.ForAllAsync(40, async random =>
        {
            await ClearAsync(op);
            for (var step = 0; step < 20; step++)
            {
                var scheduleValid = random.Chance();
                var zoneValid = random.Next(3) > 0;
                var schedule = random.Pick(scheduleValid ? _validSchedules : _invalidSchedules);
                var (mode, zone) = random.Pick(zoneValid ? _validZones : _invalidZones);
                var name = random.Pick(names);
                var options = new RecurringJobOptions { TimeMode = mode, TimeZone = zone };
                var strict = random.Chance();
                var before = await op.StoredAsync();
                var because = $"step {step}: {(strict ? "add" : "add or update")} {name} with \"{schedule}\" in {mode} {zone ?? "(no zone)"}";

                Exception? failure = null;
                try
                {
                    if (strict)
                    {
                        await op.Manager.AddAsync<PlainJob>(name, schedule, options: options, ct: Ct);
                    }
                    else
                    {
                        await op.Manager.AddOrUpdateAsync<PlainJob>(name, schedule, options: options, ct: Ct);
                    }
                }
                catch (Exception exception) when (exception is ArgumentException or RecurringJobRejectedException)
                {
                    failure = exception;
                }

                if (!scheduleValid || !zoneValid)
                {
                    failure.Should().BeOfType<ArgumentException>(because);
                }
                else if (strict && before.Any(j => j.Name == name))
                {
                    failure.Should().BeOfType<RecurringJobRejectedException>(because);
                }
                else
                {
                    failure.Should().BeNull(because);
                }

                if (failure is not null)
                {
                    (await op.StoredAsync()).Should().Equal(before, because);
                    continue;
                }

                var stored = (await op.Memory.RecurringAsync(name))!;
                (stored.Schedule, stored.TimeMode, stored.TimeZone).Should().Be((schedule, mode, zone), because);
                var parsed = Schedule.Parse(stored.Schedule);
                var resolved = ScheduleTimeZone.Resolve(stored.TimeMode, stored.TimeZone);
                Schedule.NextOccurrence(parsed, op.StoreClock.Now, resolved).Should().NotBeNull(because);
            }
        });
    }

    [Fact]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "TECH-25")]
    public async Task ForRandomSchedulesZonesAndCounts_TheNextOccurrencesAreThatManyStrictlyIncreasingInstants_EachTheNextAfterTheOneBefore()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        string[] zones = ["UTC", .. DaylightSavingZones];

        await RandomCases.ForAllAsync(60, async random =>
        {
            await ClearAsync(op);
            op.StoreClock.Now = At(random.Next(2000, 2038), random.Next(1, 13), random.Next(1, 29), random.Next(24), random.Next(60), random.Next(60));
            var schedule = random.Pick(_validSchedules);
            var zoneId = random.Pick(zones);
            var options = zoneId == "UTC" ? null : new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = zoneId };
            var count = random.Next(1, 60);
            await op.Manager.AddAsync<PlainJob>("job", schedule, options: options, ct: Ct);
            var because = $"\"{schedule}\" in {zoneId} from {op.StoreClock.Now:O}";

            var occurrences = await op.Manager.GetNextOccurrencesAsync("job", count, Ct);

            occurrences.Should().HaveCount(count, because).And.BeInAscendingOrder(because).And.OnlyHaveUniqueItems(because);
            occurrences[0].Should().Be((await op.Memory.RecurringAsync("job"))!.NextRunAt!.Value, because);
            var zone = zoneId == "UTC" ? TimeZoneInfo.Utc : ScheduleTimeZone.FindIanaZone(zoneId);
            for (var i = 1; i < occurrences.Count; i++)
            {
                occurrences[i].Should().Be(Schedule.NextOccurrence(Schedule.Parse(schedule), occurrences[i - 1], zone)!.Value, because);
            }
        });
    }

    private static async Task CheckRemovalAsync(RecurringOperator op, string name, RecurringJobRecord? before, string because)
    {
        var act = () => op.Manager.RemoveAsync(name, Ct);
        switch (before)
        {
            case null:
                (await act()).Should().BeFalse(because);
                break;
            case { Origin: RecurringJobOrigin.Runtime } or { State: RecurringJobState.Orphaned }:
                (await act()).Should().BeTrue(because);
                (await op.Memory.RecurringAsync(name)).Should().BeNull(because);
                break;
            default:
                (await act.Should().ThrowAsync<RecurringJobRejectedException>(because)).Which.Message
                    .Should().Contain("would be re-created at the next start", because);
                (await op.Memory.RecurringAsync(name)).Should().Be(before, because);
                break;
        }
    }

    private static async Task CheckPauseOrResumeAsync(RecurringOperator op, string name, RecurringJobRecord? before, bool pause, string because)
    {
        Func<Task<bool>> act = pause ? () => op.Manager.PauseAsync(name, Ct) : () => op.Manager.ResumeAsync(name, Ct);
        var from = pause ? RecurringJobState.Active : RecurringJobState.Paused;
        if (before is null || before.State == RecurringJobState.Orphaned)
        {
            (await act.Should().ThrowAsync<RecurringJobRejectedException>(because)).Which.Reason
                .Should().Be(before is null ? RecurringJobRejection.NotFound : RecurringJobRejection.Orphaned, because);
            (await op.Memory.RecurringAsync(name)).Should().Be(before, because);
            return;
        }

        (await act()).Should().Be(before.State == from, because);
        var after = (await op.Memory.RecurringAsync(name))!;
        var expected = before.State != from
            ? before
            : before with
            {
                State = pause ? RecurringJobState.Paused : RecurringJobState.Active,
                NextRunAt = pause ? before.NextRunAt : Schedule.NextOccurrence(Schedule.Parse(before.Schedule), op.StoreClock.Now, TimeZoneInfo.Utc),
            };
        after.Should().BeEquivalentTo(expected, o => o.Excluding(j => j.Version), because);
    }

    private static async Task CheckEditAsync(RecurringOperator op, Random random, string name, RecurringJobRecord? before, string because)
    {
        var schedule = random.Pick(_validSchedules);
        var payload = new PlainJob("ops", random.Next(1000));
        var act = () => op.Manager.AddOrUpdateAsync(name, schedule, payload, ct: Ct);
        var refusal = before switch
        {
            null => (RecurringJobRejection?)null,
            { Origin: RecurringJobOrigin.Configuration } => RecurringJobRejection.DefinedInConfiguration,
            { Origin: RecurringJobOrigin.Code, AllowRuntimeOverride: false } => RecurringJobRejection.DefinedInCode,
            { State: RecurringJobState.Orphaned } => RecurringJobRejection.Orphaned,
            _ => null,
        };
        if (refusal is { } reason)
        {
            (await act.Should().ThrowAsync<RecurringJobRejectedException>(because)).Which.Reason.Should().Be(reason, because);
            (await op.Memory.RecurringAsync(name)).Should().Be(before, because);
            return;
        }

        (await act()).Should().Be(before is null, because);
        var after = (await op.Memory.RecurringAsync(name))!;
        (after.Schedule, after.Payload).Should().Be((schedule, PayloadOf(payload)), because);
        if (before is not null)
        {
            (after.Origin, after.State, after.DefinitionHash, after.AllowRuntimeOverride)
                .Should().Be((before.Origin, before.State, before.DefinitionHash, before.AllowRuntimeOverride), because);
        }
    }

    /// <summary>Removes the job where the manager allows it, as an operator who tries and accepts a refusal would.</summary>
    private static async Task RemoveIfAllowedAsync(RecurringOperator op, string name)
    {
        try
        {
            await op.Manager.RemoveAsync(name, Ct);
        }
        catch (RecurringJobRejectedException exception) when (exception.Reason == RecurringJobRejection.WouldBeRecreated)
        {
        }
    }

    private static async Task ClearAsync(RecurringOperator op)
    {
        foreach (var job in await op.StoredAsync())
        {
            await op.Memory.EditDirectlyAsync(job.Name, _ => null);
        }
    }
}

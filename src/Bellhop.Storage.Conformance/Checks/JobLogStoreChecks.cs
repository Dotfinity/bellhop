using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A job's captured log and progress checked the same way on every store: each store's tests call these with its own
/// <see cref="ContinuationStore"/>, empty and with its schema in place. Lines are appended only while a run holds the job,
/// kept first come up to the limit with a mark at the cut, counted across every attempt, and read back exactly; progress
/// is replaced whole by each report of the holding run; and both live exactly as long as the job.
/// </summary>
internal static class JobLogStoreChecks
{
    /// <summary>Text a refused value holds, so a message can be searched for it.</summary>
    public const string Marker = "zq";

    private static readonly TimeSpan _week = TimeSpan.FromDays(7);
    private static readonly TimeSpan _month = TimeSpan.FromDays(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A line written at <see cref="CapturedLog.At"/> unless another time is given.</summary>
    public static JobLogLine Line(
        string message,
        int attempt = 1,
        LogLevel level = LogLevel.Information,
        string category = "Billing.Export",
        IReadOnlyList<KeyValuePair<string, string?>>? properties = null,
        string? exception = null,
        DateTimeOffset? at = null) => new()
        {
            At = at ?? CapturedLog.At,
            Level = level,
            Category = category,
            Message = message,
            Properties = properties ?? [],
            Exception = exception,
            Attempt = attempt,
        };

    /// <summary>
    /// Lines no store can keep, each named by what is wrong with it; every one whose text is wrong holds
    /// <see cref="Marker"/>.
    /// </summary>
    public static IReadOnlyList<(string Kind, JobLogLine? Line)> InvalidLines()
    {
        var nul = Marker + (char)0;
        var high = Marker + (char)0xD800;
        var low = (char)0xDC00 + Marker;
        static IReadOnlyList<KeyValuePair<string, string?>> One(string key, string? value) => [new("fine", "v"), new(key, value)];

        return
        [
            ("level None", Line("m", level: LogLevel.None)),
            ("an undefined level", Line("m", level: (LogLevel)42)),
            ("attempt 0", Line("m", attempt: 0)),
            ("a negative attempt", Line("m", attempt: -1)),
            ("an empty category", Line("m", category: string.Empty)),
            ("a null category", Line("m", category: null!)),
            ("a category one character too long", Line("m", category: Marker + new string('c', JobLogLine.MaxCategoryLength - 1))),
            ("a NUL in the category", Line("m", category: nul)),
            ("an unpaired surrogate in the category", Line("m", category: high)),
            ("a null message", Line(null!)),
            ("a NUL in the message", Line(nul)),
            ("an unpaired high surrogate in the message", Line(high)),
            ("an unpaired low surrogate in the message", Line(low)),
            ("a NUL in the exception", Line("m", exception: nul)),
            ("an unpaired surrogate in the exception", Line("m", exception: low)),
            ("null properties", new JobLogLine { At = CapturedLog.At, Level = LogLevel.Information, Category = "c", Message = "m", Attempt = 1, Properties = null! }),
            ("an empty key", Line("m", properties: One(string.Empty, "v"))),
            ("a null key", Line("m", properties: One(null!, "v"))),
            ("a key one character too long", Line("m", properties: One(Marker + new string('k', JobLogLine.MaxPropertyKeyLength - 1), "v"))),
            ("a NUL in a key", Line("m", properties: One(nul, "v"))),
            ("an unpaired surrogate in a key", Line("m", properties: One(high, "v"))),
            ("a NUL in a value", Line("m", properties: One("k", nul))),
            ("an unpaired surrogate in a value", Line("m", properties: One("k", low))),
            ("a null line", null),
        ];
    }

    public static async Task AppendedLines_AreReadBackWithEveryField_InTheOrderWritten_ANewLogIsEmpty_AndAnUnknownIdReadsNullAsync(ContinuationStore s)
    {
        var store = s.Store;
        var (id, claim) = await s.ProcessingAsync();
        var quiet = (await store.CreateJobAsync(ContinuationStore.Parent(), ContinuationStore.Client, Ct)).JobId;
        var gone = (await store.CreateJobAsync(ContinuationStore.Parent(), ContinuationStore.Client, Ct)).JobId;
        (await store.DeleteJobAsync(gone, "operator", Ct)).Should().NotBeNull();
        (await store.GetJobLogAsync(id, Ct)).Should().BeEquivalentTo(new JobLog { Lines = [], Truncated = false, Size = 0 }, "a run that logged nothing yet leaves an empty log");
        var before = await s.JobAsync(id);
        var transitions = (await s.HistoryAsync(id)).Count;

        KeyValuePair<string, string?>[] written = [new("Rows", "3"), new("Tenant", null), new("Note", string.Empty), new("Rows", "4")];
        var given = written.ToList();
        var first = new[]
        {
            Line("exported {Rows} rows", properties: given),
            Line(string.Empty, level: LogLevel.Error, exception: "System.InvalidOperationException: it failed\n   at Export.Run()", at: CapturedLog.At.AddMilliseconds(1.5)),
        };
        var second = new[]
        {
            Line("naïve café ✓ 😀", level: LogLevel.Trace, category: "Ünïcode.Kategorie", properties: [new("ключ", "значение 😀")], at: CapturedLog.At.AddSeconds(1)),
            Line("debug", level: LogLevel.Debug, at: CapturedLog.At.AddSeconds(2)),
            Line("warning", level: LogLevel.Warning, at: CapturedLog.At.AddMinutes(-1)),
            Line("critical", level: LogLevel.Critical, category: " ", at: CapturedLog.At.AddDays(1)),
        };

        (await store.AppendJobLogAsync(id, claim.LeaseToken, new JobLogAppend { Lines = first, Limit = CapturedLog.Limit }, Ct)).Should().Be(JobLogAppendOutcome.Appended);
        given[0] = new("Rows", "changed");
        given.Add(new("Late", "added"));
        (await store.AppendJobLogAsync(id, claim.LeaseToken, new JobLogAppend { Lines = second, Limit = CapturedLog.Limit }, Ct)).Should().Be(JobLogAppendOutcome.Appended);
        (await store.AppendJobLogAsync(id, claim.LeaseToken, new JobLogAppend { Lines = [], Limit = CapturedLog.Limit }, Ct)).Should().Be(JobLogAppendOutcome.Appended, "an append of no lines changes nothing");

        var expected = new[] { Line("exported {Rows} rows", properties: written), first[1] }.Concat(second).ToList();
        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Should().BeEquivalentTo(expected, o => o.WithStrictOrdering(), "each line reads back as written, and changing the caller's list afterwards changes nothing stored");
        (log.Truncated, log.Size).Should().Be((false, expected.Sum(l => l.Size)));
        (await s.JobAsync(id)).Should().BeEquivalentTo(before, "an append changes nothing else of the job");
        (await s.HistoryAsync(id)).Should().HaveCount(transitions, "an append records no transition");
        (await store.GetJobLogAsync(quiet, Ct)).Should().BeEquivalentTo(new JobLog { Lines = [], Truncated = false, Size = 0 }, "a job that never ran has an empty log");
        (await store.GetJobLogAsync(gone, Ct)).Should().BeNull("the store has no such job");
    }

    public static async Task KeepFirst_LinesPastTheLimitAreDropped_TheLogIsMarked_AndOnceMarkedStoresNothingMore_ByAnyAttemptAsync(ContinuationStore s)
    {
        var store = s.Store;
        var a = Line("the first line");
        var b = Line("the second line, a little longer");
        var c = Line("the third line, which no longer fits under the limit");
        var d = Line("4");
        var limit = a.Size + b.Size + c.Size - 1;
        (a.Size + b.Size + d.Size).Should().BeLessThanOrEqualTo(limit, "the line after the cut would fit by itself");

        var (cut, cutRun) = await s.ProcessingAsync();
        (await AppendAsync(store, cut, cutRun.LeaseToken, limit, false, a, b, c, d)).Should().Be(JobLogAppendOutcome.Truncated);
        var log = (await store.GetJobLogAsync(cut, Ct))!;
        log.Lines.Should().BeEquivalentTo([a, b], o => o.WithStrictOrdering(), "the lines are kept first come, and none after the first that does not fit");
        (log.Truncated, log.Size).Should().Be((true, a.Size + b.Size));
        log.Size.Should().BeLessThanOrEqualTo(limit);
        (await AppendAsync(store, cut, cutRun.LeaseToken, limit, false, d)).Should().Be(JobLogAppendOutcome.Truncated, "a marked log stores no further line, even one that fits");
        (await AppendAsync(store, cut, cutRun.LeaseToken, CapturedLog.Limit, false, d)).Should().Be(JobLogAppendOutcome.Truncated, "nor under a larger limit");
        (await AppendAsync(store, cut, cutRun.LeaseToken, limit, false)).Should().Be(JobLogAppendOutcome.Truncated, "a marked log answers Truncated to any append");
        (await store.GetJobLogAsync(cut, Ct)).Should().BeEquivalentTo(log);

        var (big, bigRun) = await s.ProcessingAsync();
        var huge = Line(new string('x', 200));
        (await AppendAsync(store, big, bigRun.LeaseToken, huge.Size - 1, false, huge, d)).Should().Be(JobLogAppendOutcome.Truncated);
        (await AppendAsync(store, big, bigRun.LeaseToken, CapturedLog.Limit, false, d)).Should().Be(JobLogAppendOutcome.Truncated);
        (await store.GetJobLogAsync(big, Ct)).Should().BeEquivalentTo(new JobLog { Lines = [], Truncated = true, Size = 0 }, "a line larger than the limit is dropped, and marks the log");

        var (marked, markedRun) = await s.ProcessingAsync();
        (await AppendAsync(store, marked, markedRun.LeaseToken, CapturedLog.Limit, true, a)).Should().Be(JobLogAppendOutcome.Truncated);
        (await AppendAsync(store, marked, markedRun.LeaseToken, CapturedLog.Limit, false, b)).Should().Be(JobLogAppendOutcome.Truncated);
        log = (await store.GetJobLogAsync(marked, Ct))!;
        log.Lines.Should().BeEquivalentTo([a], "the writer's mark goes after the lines it gave");
        (log.Truncated, log.Size).Should().Be((true, a.Size));

        var (empty, emptyRun) = await s.ProcessingAsync();
        (await AppendAsync(store, empty, emptyRun.LeaseToken, CapturedLog.Limit, true)).Should().Be(JobLogAppendOutcome.Truncated);
        (await store.GetJobLogAsync(empty, Ct)).Should().BeEquivalentTo(new JobLog { Lines = [], Truncated = true, Size = 0 }, "the writer can mark a log it gave no line");

        var (full, fullRun) = await s.ProcessingAsync();
        (await AppendAsync(store, full, fullRun.LeaseToken, a.Size + b.Size, false, a)).Should().Be(JobLogAppendOutcome.Appended);
        (await AppendAsync(store, full, fullRun.LeaseToken, a.Size + b.Size, false, b)).Should().Be(JobLogAppendOutcome.Appended, "a line that fills the log exactly fits");
        log = (await store.GetJobLogAsync(full, Ct))!;
        log.Lines.Should().BeEquivalentTo([a, b], o => o.WithStrictOrdering());
        (log.Truncated, log.Size).Should().Be((false, a.Size + b.Size));
        var oneByte = Line(string.Empty, category: "c");
        oneByte.Size.Should().Be(1);
        (await AppendAsync(store, full, fullRun.LeaseToken, a.Size + b.Size, false, oneByte)).Should().Be(JobLogAppendOutcome.Truncated, "one byte past the limit does not fit");
        (await store.GetJobLogAsync(full, Ct))!.Lines.Should().HaveCount(2);

        await s.ExpireLeaseAsync(cut);
        (await store.RecoverExpiredLeasesAsync(100, "sweeper", Ct)).Select(j => j.Id).Should().Contain(cut);
        var retry = await s.ClaimAsync(cut);
        retry.Job.Attempt.Should().Be(2);
        (await AppendAsync(store, cut, retry.LeaseToken, CapturedLog.Limit, false, Line("attempt 2 starts", attempt: 2))).Should().Be(JobLogAppendOutcome.Truncated, "the mark holds for every later attempt");
        log = (await store.GetJobLogAsync(cut, Ct))!;
        log.Lines.Should().BeEquivalentTo([a, b], o => o.WithStrictOrdering());
        log.Truncated.Should().BeTrue();
    }

    public static async Task TheLimitCountsTheLinesOfEveryAttempt_AndARequeueKeepsTheLogAndTheProgressAsync(ContinuationStore s)
    {
        var store = s.Store;
        var a1 = Line("attempt 1 starts");
        var b1 = Line("attempt 1 reads the file", level: LogLevel.Warning);
        var c2 = Line("attempt 2 starts", attempt: 2);
        var d2 = Line("attempt 2 goes on past the job's limit", attempt: 2);
        var limit = a1.Size + b1.Size + c2.Size + d2.Size - 1;

        var (id, first) = await s.ProcessingAsync();
        (await AppendAsync(store, id, first.LeaseToken, limit, false, a1, b1)).Should().Be(JobLogAppendOutcome.Appended);
        (await store.SetJobProgressAsync(id, first.LeaseToken, 0.25, "attempt 1", Ct)).Should().BeTrue();
        await s.ExpireLeaseAsync(id);
        (await store.RecoverExpiredLeasesAsync(100, "sweeper", Ct)).Select(j => j.Id).Should().Equal(id);
        var interrupted = await s.JobAsync(id);
        (interrupted.State, interrupted.Progress?.Attempt).Should().Be((JobState.Enqueued, (int?)1), "a lost run's progress stays");
        (await CapturedLog.MessagesAsync(store, id)).Should().HaveCount(2, "a lost run's lines stay");

        var second = await s.ClaimAsync(id);
        second.Job.Attempt.Should().Be(2);
        (await AppendAsync(store, id, second.LeaseToken, limit, false, c2, d2)).Should().Be(JobLogAppendOutcome.Truncated, "the earlier attempt's lines count against the limit");
        (await store.SetJobProgressAsync(id, second.LeaseToken, 0.5, "attempt 2", Ct)).Should().BeTrue();
        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Should().BeEquivalentTo([a1, b1, c2], o => o.WithStrictOrdering());
        (log.Truncated, log.Size).Should().Be((true, a1.Size + b1.Size + c2.Size));
        log.Size.Should().BeLessThanOrEqualTo(limit, "every attempt's lines together stay under one limit");

        (await store.EndRunAsync(id, second.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        var progress = (await s.JobAsync(id)).Progress;
        (progress?.Fraction, progress?.Message, progress?.Attempt).Should().Be(((double?)0.5, "attempt 2", (int?)2));
        var requeue = await store.RequeueJobAsync(id, "operator", JobState.Succeeded, Ct);
        (requeue?.Outcome, requeue?.Job.State).Should().Be(((JobRequeueOutcome?)JobRequeueOutcome.Requeued, (JobState?)JobState.Enqueued));
        (await s.JobAsync(id)).Progress.Should().BeEquivalentTo(progress, "a requeue keeps the progress");
        (await store.GetJobLogAsync(id, Ct)).Should().BeEquivalentTo(log, "a requeue keeps the log, its mark and its size");

        var third = await s.ClaimAsync(id);
        (await AppendAsync(store, id, third.LeaseToken, CapturedLog.Limit, false, Line("after the requeue"))).Should().Be(JobLogAppendOutcome.Truncated, "the log stays marked after a requeue");
        (await store.GetJobLogAsync(id, Ct)).Should().BeEquivalentTo(log);
    }

    /// <summary>
    /// Eight writers append two equal lines at a time to one held job at once, under a limit of a hundred and a half
    /// lines. Returns the job's id, for a store's own look at how it numbered the lines.
    /// </summary>
    public static async Task<JobId> SeveralWritersAtOnce_NeverTakeTheLogPastTheLimit_AndEachWritersLinesKeepTheirOrderAsync(ContinuationStore s)
    {
        const int Writers = 8;
        const int Batches = 12;
        var store = s.Store;
        var (id, claim) = await s.ProcessingAsync();
        JobLogLine WriterLine(int writer, int n) => Line($"writer {writer} line {n:D2}", category: "Concurrent");
        var size = WriterLine(0, 0).Size;
        var limit = (100 * size) + (size / 2);

        var outcomes = await RaceGate.RunAsync(
            Writers,
            async w =>
            {
                var appended = new List<JobLogAppendOutcome>();
                for (var batch = 0; batch < Batches; batch++)
                {
                    appended.Add(await AppendAsync(store, id, claim.LeaseToken, limit, false, WriterLine(w, 2 * batch), WriterLine(w, (2 * batch) + 1)));
                }

                return appended;
            });

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Should().HaveCount(100, "lines are stored until the first that does not fit, and no line after it");
        (log.Truncated, log.Size).Should().Be((true, 100 * size));
        log.Size.Should().BeLessThanOrEqualTo(limit);
        var messages = log.Lines.Select(l => l.Message).ToList();
        messages.Should().OnlyHaveUniqueItems("no line is stored twice");
        for (var w = 0; w < Writers; w++)
        {
            var mine = messages.Where(m => m.StartsWith($"writer {w} ", StringComparison.Ordinal)).ToList();
            mine.Should().Equal(Enumerable.Range(0, mine.Count).Select(n => WriterLine(w, n).Message), "writer {0}'s lines are a prefix of what it wrote, in its order", w);
            outcomes[w].SkipWhile(o => o == JobLogAppendOutcome.Appended).Should().OnlyContain(o => o == JobLogAppendOutcome.Truncated, "once writer {0} saw the mark, it sees it on every later append", w);
            var appended = outcomes[w].Count(o => o == JobLogAppendOutcome.Appended);
            mine.Count.Should().BeInRange(2 * appended, (2 * appended) + 1, "writer {0}'s appends answered Appended for exactly the lines stored, and the cut may fall inside its next one", w);
        }

        outcomes.SelectMany(o => o).Should().Contain(JobLogAppendOutcome.Truncated, "the writers wrote more than the limit holds");
        return id;
    }

    public static async Task AppendAndProgress_FromARunThatDoesNotHoldTheJob_AnswerNotHeld_AndChangeNothingAsync(ContinuationStore s)
    {
        var store = s.Store;
        var gone = (await store.CreateJobAsync(ContinuationStore.Parent(), ContinuationStore.Client, Ct)).JobId;
        (await store.DeleteJobAsync(gone, "operator", Ct)).Should().NotBeNull();
        var enqueued = (await store.CreateJobAsync(ContinuationStore.Parent(), ContinuationStore.Client, Ct)).JobId;
        var (held, heldRun) = await LoggedRunAsync(s, "held");
        var (succeeded, succeededRun) = await LoggedRunAsync(s, "succeeded");
        (await store.EndRunAsync(succeeded, succeededRun.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        var (failed, failedRun) = await LoggedRunAsync(s, "failed");
        (await store.EndRunAsync(failed, failedRun.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        var snapshot = await SnapshotAsync(s, enqueued, held, succeeded, failed);

        foreach (var (id, token, why) in new[]
        {
            (gone, heldRun.LeaseToken, "the job is unknown"),
            (enqueued, heldRun.LeaseToken, "the job is not processing"),
            (held, "another-attempts-token", "the job is held under another token"),
            (succeeded, succeededRun.LeaseToken, "the job succeeded"),
            (failed, failedRun.LeaseToken, "the job failed and waits for its retry"),
        })
        {
            (await AppendAsync(store, id, token, CapturedLog.Limit, false, Line("late"))).Should().Be(JobLogAppendOutcome.NotHeld, why);
            (await AppendAsync(store, id, token, CapturedLog.Limit, true)).Should().Be(JobLogAppendOutcome.NotHeld, why);
            (await store.SetJobProgressAsync(id, token, 0.9, "late", Ct)).Should().BeFalse(why);
        }

        (await SnapshotAsync(s, enqueued, held, succeeded, failed)).Should().BeEquivalentTo(snapshot, o => o.WithStrictOrdering(), "nothing changed");
        (await store.GetJobLogAsync(gone, Ct)).Should().BeNull();

        await s.ExpireLeaseAsync(held);
        (await store.RecoverExpiredLeasesAsync(100, "sweeper", Ct)).Select(j => j.Id).Should().Contain(held);
        (await AppendAsync(store, held, heldRun.LeaseToken, CapturedLog.Limit, false, Line("lost"))).Should().Be(JobLogAppendOutcome.NotHeld, "the lost run's lease ended");
        var retry = await s.ClaimAsync(held);
        retry.LeaseToken.Should().NotBe(heldRun.LeaseToken);
        (await AppendAsync(store, held, heldRun.LeaseToken, CapturedLog.Limit, false, Line("lost"))).Should().Be(JobLogAppendOutcome.NotHeld, "a new claim holds the job now");
        (await store.SetJobProgressAsync(held, heldRun.LeaseToken, 0.9, "lost", Ct)).Should().BeFalse("a stale run's progress is refused");
        (await CapturedLog.MessagesAsync(store, held)).Should().Equal("held");
        var kept = (await s.JobAsync(held)).Progress;
        (kept?.Fraction, kept?.Message, kept?.Attempt).Should().Be(((double?)0.3, "held", (int?)1));

        (await AppendAsync(store, held, retry.LeaseToken, CapturedLog.Limit, false, Line("attempt 2", attempt: 2))).Should().Be(JobLogAppendOutcome.Appended);
        (await store.SetJobProgressAsync(held, retry.LeaseToken, 0.1, "attempt 2", Ct)).Should().BeTrue();
        (await CapturedLog.MessagesAsync(store, held)).Should().Equal("held", "attempt 2");
        var current = (await s.JobAsync(held)).Progress;
        (current?.Fraction, current?.Message, current?.Attempt).Should().Be(((double?)0.1, "attempt 2", (int?)2), "the current run's report is the job's attempt now");
    }

    public static async Task SetJobProgress_StoresTheFractionMessageAttemptAndTheStoresTime_EachReportReplacingTheLast_AndRefusesInvalidValuesAsync(ContinuationStore s)
    {
        var store = s.Store;
        var (id, claim) = await s.ProcessingAsync();
        (await s.JobAsync(id)).Progress.Should().BeNull("no progress was reported yet");
        var transitions = (await s.HistoryAsync(id)).Count;

        await s.PassTimeAsync(TimeSpan.FromMinutes(1));
        (await store.SetJobProgressAsync(id, claim.LeaseToken, 0.5, "halfway", Ct)).Should().BeTrue();
        var first = (await s.JobAsync(id)).Progress!;
        (first.Fraction, first.Message, first.Attempt).Should().Be((0.5, "halfway", 1));

        await s.PassTimeAsync(TimeSpan.FromMinutes(1));

        // Read again: passing time may move the stored report back rather than the store's clock forward.
        var firstAfterThePass = (await s.JobAsync(id)).Progress!.ReportedAt;
        (await store.SetJobProgressAsync(id, claim.LeaseToken, 0.8, "most of it", Ct)).Should().BeTrue();
        var second = (await s.JobAsync(id)).Progress!;
        (second.Fraction, second.Message, second.Attempt).Should().Be((0.8, "most of it", 1));
        second.ReportedAt.Should().BeAfter(firstAfterThePass, "each report is stored with the store's time when it is made, after the last");

        (await store.SetJobProgressAsync(id, claim.LeaseToken, 0.9, null, Ct)).Should().BeTrue();
        var cleared = (await s.JobAsync(id)).Progress!;
        (cleared.Fraction, cleared.Message).Should().Be((0.9, (string?)null), "a report without a message leaves none");
        (await store.SetJobProgressAsync(id, claim.LeaseToken, 0, string.Empty, Ct)).Should().BeTrue();
        var empty = (await s.JobAsync(id)).Progress!;
        (empty.Fraction, empty.Message).Should().Be((0d, string.Empty), "an empty message is a message");
        var longest = new string('m', JobProgress.MaxMessageLength - 2) + "😀";
        (await store.SetJobProgressAsync(id, claim.LeaseToken, 1, longest, Ct)).Should().BeTrue();
        var last = (await s.JobAsync(id)).Progress!;
        (last.Fraction, last.Message, last.Attempt).Should().Be((1d, longest, 1));

        foreach (var fraction in new[] { -0.1, 1.1, double.NaN, double.PositiveInfinity, double.NegativeInfinity, Math.BitDecrement(0d), Math.BitIncrement(1d) })
        {
            (await FluentActions.Awaiting(() => store.SetJobProgressAsync(id, claim.LeaseToken, fraction, "m", Ct))
                .Should().ThrowExactlyAsync<ArgumentOutOfRangeException>($"{fraction} is no fraction from 0 to 1")).Which.ParamName.Should().Be("fraction");
        }

        foreach (var (kind, message) in new[]
        {
            ("one character too long", Marker + new string('m', JobProgress.MaxMessageLength - 1)),
            ("a NUL", Marker + (char)0),
            ("an unpaired high surrogate", Marker + (char)0xD800),
            ("an unpaired low surrogate", (char)0xDC00 + Marker),
        })
        {
            var refused = (await FluentActions.Awaiting(() => store.SetJobProgressAsync(id, claim.LeaseToken, 0.2, message, Ct))
                .Should().ThrowExactlyAsync<ArgumentException>($"a message with {kind} is refused")).Which;
            refused.ParamName.Should().Be("message");
            refused.Message.Should().NotContain(Marker, "the message never quotes the refused text ({0})", kind);
        }

        (await s.JobAsync(id)).Progress.Should().BeEquivalentTo(last, "a refused report changes nothing");
        await s.PassTimeAsync(TimeSpan.FromMinutes(1));
        (await store.EndRunAsync(id, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

        var history = await s.HistoryAsync(id);
        history.Should().HaveCount(transitions + 1, "a report records no transition");
        var reported = (await s.JobAsync(id)).Progress!;
        (reported.Fraction, reported.Message).Should().Be((1d, longest), "the progress stays with the finished job");
        reported.ReportedAt.Should().BeAfter(history[transitions - 1].At, "it was reported after the claim, by the store's clock")
            .And.BeBefore(history[transitions].At, "and before the run ended");
    }

    public static async Task AnAppendWithAnInvalidLine_IsRefusedWithoutQuotingIt_AndStoresNoLineOfItAsync(ContinuationStore s)
    {
        var store = s.Store;
        var (id, claim) = await s.ProcessingAsync();
        var before = Line("before the refusals");
        (await AppendAsync(store, id, claim.LeaseToken, CapturedLog.Limit, false, before)).Should().Be(JobLogAppendOutcome.Appended);
        var valid = Line("valid, but in a refused append");

        foreach (var (kind, line) in InvalidLines())
        {
            var refused = (await FluentActions.Awaiting(() => store.AppendJobLogAsync(
                    id, claim.LeaseToken, new JobLogAppend { Lines = [valid, line!], Limit = CapturedLog.Limit }, Ct))
                .Should().ThrowExactlyAsync<ArgumentException>($"a line with {kind} is refused")).Which;
            refused.ParamName.Should().Be("append");
            refused.Message.Should().Contain("Line 1").And.NotContain(Marker, "the message never quotes the line ({0})", kind);
        }

        (await FluentActions.Awaiting(() => store.AppendJobLogAsync(id, claim.LeaseToken, new JobLogAppend { Lines = null!, Limit = CapturedLog.Limit }, Ct))
            .Should().ThrowExactlyAsync<ArgumentException>()).Which.ParamName.Should().Be("append");
        foreach (var limit in new[] { 0L, -1L, long.MinValue })
        {
            (await FluentActions.Awaiting(() => store.AppendJobLogAsync(id, claim.LeaseToken, new JobLogAppend { Lines = [valid], Limit = limit }, Ct))
                .Should().ThrowExactlyAsync<ArgumentOutOfRangeException>($"a limit of {limit} is refused")).Which.ParamName.Should().Be("append");
        }

        var append = new JobLogAppend { Lines = [valid], Limit = CapturedLog.Limit };
        await FluentActions.Awaiting(() => store.AppendJobLogAsync(id, claim.LeaseToken, null!, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.AppendJobLogAsync(null!, claim.LeaseToken, append, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.AppendJobLogAsync(id, null!, append, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.SetJobProgressAsync(null!, claim.LeaseToken, 0.5, null, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.SetJobProgressAsync(id, null!, 0.5, null, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.GetJobLogAsync(null!, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.AppendJobLogAsync(id, claim.LeaseToken, append, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.SetJobProgressAsync(id, claim.LeaseToken, 0.5, "cancelled", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        var log = (await store.GetJobLogAsync(id, Ct))!;
        log.Lines.Should().BeEquivalentTo([before], "a refused append stores none of its lines, the valid ones before the invalid one included");
        (log.Truncated, log.Size).Should().Be((false, before.Size));
        (await s.JobAsync(id)).Progress.Should().BeNull();

        var edges = new[]
        {
            Line(string.Empty, category: new string('c', JobLogLine.MaxCategoryLength)),
            Line("blank category", category: " "),
            Line("longest key", properties: [new(new string('k', JobLogLine.MaxPropertyKeyLength), null)]),
            Line("paired surrogates 😀", exception: "😀", properties: [new("😀", "😀")]),
        };
        (await AppendAsync(store, id, claim.LeaseToken, CapturedLog.Limit, false, edges)).Should().Be(JobLogAppendOutcome.Appended, "every edge of the rules is a line a store keeps");
        (await store.GetJobLogAsync(id, Ct))!.Lines.Should().BeEquivalentTo(edges.Prepend(before), o => o.WithStrictOrdering());
    }

    public static async Task DeleteRetentionAndBatchRemoval_TakeTheJobsLogAndProgressWithIt_AndABystanderKeepsItsOwnAsync(ContinuationStore s)
    {
        var store = s.Store;
        var (bystander, _) = await LoggedRunAsync(s, "bystander");
        var bystanderJob = await s.JobAsync(bystander);
        var bystanderLog = await store.GetJobLogAsync(bystander, Ct);

        var (deleted, deletedRun) = await LoggedRunAsync(s, "deleted");
        (await store.EndRunAsync(deleted, deletedRun.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        (await store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();
        (await store.GetJobLogAsync(deleted, Ct)).Should().BeNull("a deleted job's log goes with it");
        (await store.GetJobAsync(deleted, Ct)).Should().BeNull("and so does its progress");

        var batch = await store.CreateBatchAsync(new NewBatch("export", [ContinuationStore.Parent(), ContinuationStore.Parent()], []), ContinuationStore.Client, Ct);
        var members = batch.Members.Select(m => m.JobId).ToList();
        foreach (var member in members)
        {
            var run = await s.ClaimAsync(member);
            await CapturedLog.AppendAsync(store, member, run.LeaseToken, "member");
            (await store.SetJobProgressAsync(member, run.LeaseToken, 1, "member", Ct)).Should().BeTrue();
            (await store.EndRunAsync(member, run.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        }

        foreach (var member in members)
        {
            await s.AgeAsync(member, _week + TimeSpan.FromMinutes(1));
        }

        (await store.RemoveExpiredBatchesAsync(_week, _week, _month, 100, "cleaner", Ct)).Should().ContainSingle()
            .Which.Members.Select(j => j.Id).Should().BeEquivalentTo(members);
        foreach (var member in members)
        {
            (await store.GetJobLogAsync(member, Ct)).Should().BeNull("member {0}'s log goes with its batch", member);
        }

        var (expired, expiredRun) = await LoggedRunAsync(s, "expired");
        (await store.EndRunAsync(expired, expiredRun.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        await s.AgeAsync(expired, _week + TimeSpan.FromMinutes(1));
        (await store.RemoveExpiredJobsAsync(_week, _week, _month, 100, "cleaner", Ct)).Jobs.Select(j => j.Id).Should().Equal(expired);
        (await store.GetJobLogAsync(expired, Ct)).Should().BeNull("an expired job's log goes with it");

        (await s.JobAsync(bystander)).Progress.Should().BeEquivalentTo(bystanderJob.Progress, "the bystander keeps its progress");
        (await store.GetJobLogAsync(bystander, Ct)).Should().BeEquivalentTo(bystanderLog, "and its log");
    }

    /// <summary>A processing job whose run has logged <paramref name="label"/> and reported 0.3 done with it as the message.</summary>
    private static async Task<(JobId Id, ClaimedJob Run)> LoggedRunAsync(ContinuationStore s, string label)
    {
        var (id, run) = await s.ProcessingAsync();
        await CapturedLog.AppendAsync(s.Store, id, run.LeaseToken, label);
        (await s.Store.SetJobProgressAsync(id, run.LeaseToken, 0.3, label, Ct)).Should().BeTrue();
        return (id, run);
    }

    private static Task<JobLogAppendOutcome> AppendAsync(IJobStore store, JobId id, string token, long limit, bool truncated, params JobLogLine[] lines) =>
        store.AppendJobLogAsync(id, token, new JobLogAppend { Lines = lines, Truncated = truncated, Limit = limit }, Ct);

    /// <summary>Each job with its log and history, for showing a call changed none of them.</summary>
    private static async Task<List<(JobInfo Job, JobLog? Log, int Transitions)>> SnapshotAsync(ContinuationStore s, params JobId[] ids)
    {
        var snapshot = new List<(JobInfo, JobLog?, int)>();
        foreach (var id in ids)
        {
            snapshot.Add((await s.JobAsync(id), await s.Store.GetJobLogAsync(id, Ct), (await s.HistoryAsync(id)).Count));
        }

        return snapshot;
    }
}

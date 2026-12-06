using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class ExecutionRecorderTests
{
    private const int _tasks = 16;

    private static readonly TimeSpan _longWait = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan _shortWait = TimeSpan.FromMilliseconds(50);

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task RecordStartAndEnd_FromManyTasksAtOnce_CountsEverySequenceOnceWithItsEnd()
    {
        const int perTask = 250;
        var recorder = new ExecutionRecorder(TimeProvider.System);

        await Together.RunAsync(_tasks, task =>
        {
            for (var i = 0; i < perTask; i++)
            {
                var sequence = (long)(task * perTask) + i;
                recorder.RecordStart(sequence);
                recorder.RecordEnd(sequence);
            }
        });

        recorder.Tally(0, _tasks * perTask).Should().Be(new JobTally(_tasks * perTask, _tasks * perTask, 0));
        var executions = recorder.Executions(0, _tasks * perTask);
        executions.Should().HaveCount(_tasks * perTask);
        executions.Values.Should().OnlyContain(e => e.Runs == 1 && e.EndTimestamp != null && e.EndTimestamp >= e.StartTimestamp);
        executions.Should().OnlyContain(pair => pair.Key == pair.Value.Sequence);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task RecordStart_SameSequencesFromManyTasksAtOnce_CountsEachOnceAndTheRestAsDuplicates()
    {
        const int sequences = 200;
        var recorder = new ExecutionRecorder(TimeProvider.System);

        await Together.RunAsync(_tasks, _ =>
        {
            for (var sequence = 0L; sequence < sequences; sequence++)
            {
                recorder.RecordStart(sequence);
                recorder.RecordEnd(sequence);
            }
        });

        recorder.Tally(0, sequences).Should().Be(new JobTally(sequences, sequences, sequences * (_tasks - 1)));
        recorder.Executions(0, sequences).Values.Should().OnlyContain(e => e.Runs == _tasks);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void RecordStart_RunTwice_KeepsTheFirstStartAndEndAndCountsOneDuplicate()
    {
        var time = new ManualTime();
        var recorder = new ExecutionRecorder(time);
        var firstStart = time.UtcNow;

        time.Timestamp = 100;
        recorder.RecordStart(7);
        time.Timestamp = 200;
        recorder.RecordEnd(7);
        time.UtcNow = firstStart.AddSeconds(5);
        time.Timestamp = 300;
        recorder.RecordStart(7);
        time.Timestamp = 400;
        recorder.RecordEnd(7);

        recorder.Executions(7, 1)[7].Should().Be(new Harness.Execution(7, firstStart, 100, 200, Runs: 2));
        recorder.Tally(7, 1).Should().Be(new JobTally(1, 1, 1));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void RecordEnd_WithNoStart_RecordsNothing()
    {
        var recorder = new ExecutionRecorder(new ManualTime());

        recorder.RecordEnd(3);

        recorder.Tally(3, 1).Should().Be(new JobTally(1, 0, 0));
        recorder.Executions(3, 1).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForStartAsync_RegisteredBeforeTheStart_CompletesTrueWhenItStarts()
    {
        var recorder = new ExecutionRecorder(TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;

        var first = recorder.WaitForStartAsync(5, _longWait, ct);
        var second = recorder.WaitForStartAsync(5, _longWait, ct);
        var other = recorder.WaitForStartAsync(6, _longWait, ct);

        first.IsCompleted.Should().BeFalse();
        second.IsCompleted.Should().BeFalse();

        recorder.RecordStart(5);

        (await first).Should().BeTrue();
        (await second).Should().BeTrue("every waiter for the sequence is released, not only the first");
        other.IsCompleted.Should().BeFalse("only sequence 5 started");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForStartAsync_RegisteredAfterTheStart_IsTrueAtOnce()
    {
        var recorder = new ExecutionRecorder(TimeProvider.System);
        recorder.RecordStart(5);

        var wait = recorder.WaitForStartAsync(5, _longWait, TestContext.Current.CancellationToken);

        wait.IsCompletedSuccessfully.Should().BeTrue();
        (await wait).Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForStartAsync_StartsFromManyTasksWhileWaitersRegister_ReleasesEveryWaiter()
    {
        const int sequences = 500;
        var recorder = new ExecutionRecorder(TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;
        var waits = new Task<bool>[sequences];

        await Together.RunAsync(2, task =>
        {
            for (var sequence = 0; sequence < sequences; sequence++)
            {
                if (task == 0)
                {
                    waits[sequence] = recorder.WaitForStartAsync(sequence, _longWait, ct);
                }
                else
                {
                    recorder.RecordStart(sequence);
                }
            }
        });

        (await Task.WhenAll(waits)).Should().OnlyContain(started => started);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForStartAsync_NoStartWithinTheTimeout_IsFalse()
    {
        var recorder = new ExecutionRecorder(TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;

        (await recorder.WaitForStartAsync(5, _shortWait, ct)).Should().BeFalse();
        (await recorder.WaitForStartAsync(5, TimeSpan.Zero, ct)).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForStartAsync_StartAfterAWaitTimedOut_IsSeenByTheNextWait()
    {
        var recorder = new ExecutionRecorder(TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;
        (await recorder.WaitForStartAsync(5, _shortWait, ct)).Should().BeFalse();

        recorder.RecordStart(5);

        (await recorder.WaitForStartAsync(5, _shortWait, ct)).Should().BeTrue();
        recorder.Tally(5, 1).Should().Be(new JobTally(1, 1, 0));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForStartAsync_TokenCancelled_EndsCancelled()
    {
        var recorder = new ExecutionRecorder(TimeProvider.System);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var wait = recorder.WaitForStartAsync(5, _longWait, cts.Token);
        await cts.CancelAsync();

        var act = () => wait;

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task ProbeSequence_Started_EndsTheProbeWaitAndIsNoSample()
    {
        var recorder = new ExecutionRecorder(TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;
        var probe = BenchNode.WaitForProbeAsync(recorder, _longWait, ct);

        recorder.RecordStart(BenchJob.ProbeSequence);
        recorder.RecordEnd(BenchJob.ProbeSequence);

        await probe;
        recorder.Tally(0, 10).Should().Be(new JobTally(10, 0, 0), "the probe's sequence, -1, is outside every measured range");
        recorder.Executions(0, 10).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task ProbeSequence_NeverStarted_FailsTheProbeWait()
    {
        var recorder = new ExecutionRecorder(TimeProvider.System);
        recorder.RecordStart(0);

        var act = () => BenchNode.WaitForProbeAsync(recorder, _shortWait, TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<InvalidOperationException>();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForExecutedAsync_EveryJobRan_IsTrue()
    {
        var recorder = new ExecutionRecorder(TimeProvider.System);
        for (var sequence = 0L; sequence < 10; sequence++)
        {
            recorder.RecordStart(sequence);
        }

        (await recorder.WaitForExecutedAsync(0, 10, _shortWait, TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForExecutedAsync_AsManyRecordedButOneOutsideTheRange_IsFalse()
    {
        // Ten executions are recorded, the count the wait asks for, but the probe's is one of them and sequence 9 never ran.
        var recorder = new ExecutionRecorder(TimeProvider.System);
        recorder.RecordStart(BenchJob.ProbeSequence);
        for (var sequence = 0L; sequence < 9; sequence++)
        {
            recorder.RecordStart(sequence);
        }

        (await recorder.WaitForExecutedAsync(0, 10, _shortWait, TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForExecutedAsync_LastJobRunsDuringTheWait_IsTrue()
    {
        var recorder = new ExecutionRecorder(TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;
        for (var sequence = 0L; sequence < 9; sequence++)
        {
            recorder.RecordStart(sequence);
        }

        var wait = recorder.WaitForExecutedAsync(0, 10, _longWait, ct);
        wait.IsCompleted.Should().BeFalse();
        recorder.RecordStart(9);

        (await wait).Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForExecutedAsync_TokenCancelled_EndsCancelled()
    {
        var recorder = new ExecutionRecorder(TimeProvider.System);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var wait = recorder.WaitForExecutedAsync(0, 1, _longWait, cts.Token);
        await cts.CancelAsync();

        var act = () => wait;

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void TallyAndExecutions_CountOnlyTheRangeAsked()
    {
        var recorder = new ExecutionRecorder(new ManualTime());
        foreach (var sequence in new long[] { 0, 4, 5, 9, 10 })
        {
            recorder.RecordStart(sequence);
        }

        recorder.RecordStart(5);

        recorder.Tally(4, 6).Should().Be(new JobTally(6, 3, 1), "4, 5 and 9 ran in 4 to 9, and 5 ran twice");
        recorder.Executions(4, 6).Keys.Should().BeEquivalentTo([4L, 5L, 9L]);
        recorder.Tally(4, 0).Should().Be(new JobTally(0, 0, 0));
    }
}

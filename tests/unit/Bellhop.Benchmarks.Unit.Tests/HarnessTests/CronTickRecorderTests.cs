using Bellhop.Benchmarks.Tests.Harness;
using Bellhop.Jobs;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class CronTickRecorderTests
{
    private const int _tasks = 16;

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task RecordStart_DistinctJobsFromManyTasksAtOnce_RecordsEachOnceWithNoDuplicates()
    {
        const int perTask = 250;
        var recorder = new CronTickRecorder(TimeProvider.System);
        var ids = Ids(_tasks * perTask);

        await Together.RunAsync(_tasks, task =>
        {
            for (var i = 0; i < perTask; i++)
            {
                recorder.RecordStart(ids[(task * perTask) + i]);
            }
        });

        // Equal on sorted ids: BeEquivalentTo compares thousands of records pairwise and takes half a minute.
        recorder.Starts().Keys.OrderBy(id => id.Value, StringComparer.Ordinal).Should().Equal(ids.OrderBy(id => id.Value, StringComparer.Ordinal));
        recorder.DuplicatesAmong(ids).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task RecordStart_SameJobsFromManyTasksAtOnce_CountsEveryRepeatAsADuplicate()
    {
        var recorder = new CronTickRecorder(TimeProvider.System);
        var ids = Ids(200);

        await Together.RunAsync(_tasks, _ =>
        {
            foreach (var id in ids)
            {
                recorder.RecordStart(id);
            }
        });

        recorder.Starts().Should().HaveCount(ids.Length);
        recorder.DuplicatesAmong(ids).Should().Be(ids.Length * (_tasks - 1));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void RecordStart_JobRunTwice_KeepsItsFirstStart()
    {
        var time = new ManualTime();
        var recorder = new CronTickRecorder(time);
        var id = new JobId("tick-1");
        var first = time.UtcNow;

        recorder.RecordStart(id);
        time.UtcNow = first.AddSeconds(3);
        recorder.RecordStart(id);

        recorder.Starts().Should().Equal(new Dictionary<JobId, DateTimeOffset> { [id] = first });
        recorder.DuplicatesAmong([id]).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void DuplicatesAmong_CountsOnlyTheJobsAskedAndNoneForJobsThatNeverRan()
    {
        var recorder = new CronTickRecorder(new ManualTime());
        var twice = new JobId("tick-twice");
        var thrice = new JobId("tick-thrice");
        recorder.RecordStart(twice);
        recorder.RecordStart(twice);
        recorder.RecordStart(thrice);
        recorder.RecordStart(thrice);
        recorder.RecordStart(thrice);

        recorder.DuplicatesAmong([twice]).Should().Be(1);
        recorder.DuplicatesAmong([twice, thrice]).Should().Be(3);
        recorder.DuplicatesAmong([new JobId("tick-never")]).Should().Be(0);
        recorder.DuplicatesAmong([]).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Starts_IsASnapshotThatLaterStartsDoNotChange()
    {
        var recorder = new CronTickRecorder(new ManualTime());
        recorder.RecordStart(new JobId("tick-1"));

        var starts = recorder.Starts();
        recorder.RecordStart(new JobId("tick-2"));

        starts.Should().ContainSingle();
        recorder.Starts().Should().HaveCount(2);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task Starts_ReadWhileTasksRecord_NeverThrows()
    {
        var recorder = new CronTickRecorder(TimeProvider.System);
        var ids = Ids(2_000);

        await Together.RunAsync(2, task =>
        {
            foreach (var id in ids)
            {
                if (task == 0)
                {
                    recorder.RecordStart(id);
                }
                else
                {
                    _ = recorder.Starts();
                }
            }
        });

        recorder.Starts().Should().HaveCount(ids.Length);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void DuplicatesAmong_NoJobs_IsRejected()
    {
        var act = () => new CronTickRecorder(new ManualTime()).DuplicatesAmong(null!);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("jobIds");
    }

    private static JobId[] Ids(int count) => [.. Enumerable.Range(0, count).Select(i => new JobId($"tick-{i}"))];
}

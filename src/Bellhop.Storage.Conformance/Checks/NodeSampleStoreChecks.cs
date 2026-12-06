using System.Globalization;
using Bellhop.Nodes;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Node metrics samples checked the same way on every store: each store's tests call these with a store of its own, empty
/// and with its schema in place. A sample reads back exactly as written, its time at the store's resolution; a node and a
/// time name one sample, so a second write of them changes nothing; reads are ordered by node ordinally and then by time;
/// and a removal takes only samples taken before the time it is given, at most as many as it is asked to, each once
/// however many nodes remove at once.
/// </summary>
/// <remarks>
/// The times are the nodes' own, so the store's clock plays no part: every time a check gives is whole seconds after
/// <see cref="ConformanceTime.Start"/>, or whole steps of the store's time resolution from one, unless it checks how a
/// time is kept.
/// </remarks>
internal static class NodeSampleStoreChecks
{
    /// <summary>When a check's samples are taken unless it says otherwise.</summary>
    private static readonly DateTimeOffset _at = ConformanceTime.Start;

    /// <summary>A time before every sample a check writes, so a read from it returns them all.</summary>
    private static readonly DateTimeOffset _everything = _at.AddDays(-30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A worker node's sample with ordinary figures, unless the caller gives others.</summary>
    public static NodeSample Sample(
        string node,
        DateTimeOffset takenAt,
        double cpu = 0.25,
        long workingSet = 210_000_000,
        long gcHeap = 64_000_000,
        long threadPoolQueue = 2,
        int inFlight = 3,
        int? concurrency = 8,
        double? workerUtilisation = 0.375) => new()
        {
            Node = node,
            TakenAt = takenAt,
            Cpu = cpu,
            WorkingSet = workingSet,
            GcHeap = gcHeap,
            ThreadPoolQueue = threadPoolQueue,
            InFlight = inFlight,
            Concurrency = concurrency,
            WorkerUtilisation = workerUtilisation,
        };

    /// <summary>A sample of a node without the worker: no concurrency, no utilisation, no job in flight.</summary>
    public static NodeSample ClientSample(string node, DateTimeOffset takenAt) =>
        Sample(node, takenAt, cpu: 0.0625, inFlight: 0, concurrency: null, workerUtilisation: null);

    public static async Task AWrittenSample_ReadsBackExactly_ItsTimeAtTheStoresResolutionAsync(IJobStore store, TimeSpan resolution)
    {
        // Times off every resolution a store may have, in offsets other than UTC: each reads back as the same instant.
        // 0.1 + 0.2, a third and the largest double below 1 have no short decimal form, so a store that keeps doubles as
        // rounded text changes them.
        NodeSample[] samples =
        [
            Sample("worker-1", _at.AddTicks(1_234_567).ToOffset(TimeSpan.FromHours(2)), cpu: 0.1 + 0.2, workerUtilisation: 1.0 / 3),
            Sample(
                "worker-2", _at.AddSeconds(1).AddTicks(7).ToOffset(TimeSpan.FromHours(-5)), cpu: 1, workingSet: long.MaxValue, gcHeap: long.MaxValue - 1,
                threadPoolQueue: long.MaxValue, inFlight: int.MaxValue, concurrency: int.MaxValue, workerUtilisation: 1),
            Sample("idle", _at, cpu: 0, workingSet: 0, gcHeap: 0, threadPoolQueue: 0, inFlight: 0, concurrency: 1, workerUtilisation: 0),
            ClientSample("dashboard-only", _at.AddMinutes(1)),
            ClientSample(new string('n', JobTransition.MaxNodeLength - 2) + "😀", _at.AddMinutes(2)),
            Sample("Ünïcode ノード", _at.AddMinutes(3), cpu: 1e-300, workerUtilisation: Math.BitDecrement(1.0)),
        ];

        (await store.GetNodeSamplesAsync(_everything, Ct)).Should().BeEmpty("a new store holds no sample");
        foreach (var sample in samples)
        {
            await store.WriteNodeSampleAsync(sample, Ct);
        }

        ShouldMatchAll(await store.GetNodeSamplesAsync(_everything, Ct), samples, resolution, "the samples written");
    }

    public static async Task Samples_AreRead_OrderedByNodeOrdinally_ThenByWhenTakenAsync(IJobStore store, TimeSpan resolution)
    {
        // Ordinal order puts upper case before lower case, '-' < '.' < digits < '_' < letters, and a letter with an accent
        // after every ASCII one, which culture-aware orders do not. Nodes that differ only in case are different nodes.
        string[] nodes = ["node-b", "Node-a", "node-a", "node_a", "node.a", "node-a1", "nöde", "Z", "节点"];
        int[] seconds = [3, 1, 2];
        var written = new List<NodeSample>();
        foreach (var second in seconds)
        {
            foreach (var node in nodes)
            {
                var sample = Sample(node, _at.AddSeconds(second), inFlight: second);
                await store.WriteNodeSampleAsync(sample, Ct);
                written.Add(sample);
            }
        }

        var read = await store.GetNodeSamplesAsync(_everything, Ct);
        read.Select(s => s.Node).Distinct().Should().Equal(
            ["Node-a", "Z", "node-a", "node-a1", "node-b", "node.a", "node_a", "nöde", "节点"], "the nodes are ordered ordinally, case included");
        ShouldMatchAll(read, written, resolution, "the samples of every node");
    }

    public static async Task ARead_ReturnsTheSamplesTakenAtOrAfterItsTime_OneAtThatVeryInstantIncludedAsync(IJobStore store, TimeSpan resolution)
    {
        var since = _at.AddSeconds(10);
        NodeSample[] samples =
        [
            Sample("node-1", _at),
            Sample("node-1", since - resolution),
            Sample("node-1", since),
            Sample("node-1", since + resolution),
            Sample("node-2", since),
            ClientSample("node-2", since.AddHours(1)),
        ];
        foreach (var sample in samples)
        {
            await store.WriteNodeSampleAsync(sample, Ct);
        }

        var fromSince = samples.Where(s => s.TakenAt >= since).ToList();
        ShouldMatchAll(await store.GetNodeSamplesAsync(since, Ct), fromSince, resolution, "the samples taken at or after the time given");
        ShouldMatchAll(
            await store.GetNodeSamplesAsync(since.ToOffset(TimeSpan.FromHours(9)), Ct), fromSince, resolution, "the samples from the same instant in another offset");
        ShouldMatchAll(await store.GetNodeSamplesAsync(since + resolution, Ct), [.. fromSince.Where(s => s.TakenAt > since)], resolution,
            "the samples from one resolution step later");
        ShouldMatchAll(await store.GetNodeSamplesAsync(_everything, Ct), samples, resolution, "every sample");
        (await store.GetNodeSamplesAsync(since.AddHours(1) + resolution, Ct)).Should().BeEmpty("no sample was taken after the last one");
    }

    public static async Task ASecondWriteOfANodeAndTime_ChangesNothing_WhateverItsFiguresAsync(IJobStore store, TimeSpan resolution)
    {
        var first = Sample("node-1", _at.AddSeconds(5), cpu: 0.5, inFlight: 4);
        await store.WriteNodeSampleAsync(first, Ct);

        NodeSample[] again =
        [
            first,
            Sample("node-1", first.TakenAt, cpu: 0.75, workingSet: 1, gcHeap: 2, threadPoolQueue: 3, inFlight: 0, concurrency: 2, workerUtilisation: 0.5),
            ClientSample("node-1", first.TakenAt.ToOffset(TimeSpan.FromHours(-3))),
        ];
        foreach (var sample in again)
        {
            await store.WriteNodeSampleAsync(sample, Ct);
        }

        var expected = new List<NodeSample> { first };
        if (resolution > TimeSpan.FromTicks(1))
        {
            // A time within the store's resolution of the first names the same sample there.
            await store.WriteNodeSampleAsync(Sample("node-1", first.TakenAt.AddTicks(1), cpu: 1), Ct);
        }

        ShouldMatchAll(await store.GetNodeSamplesAsync(_everything, Ct), expected, resolution, "the first sample, after every second write of its node and time");

        NodeSample[] others = [Sample("node-1", first.TakenAt + resolution, cpu: 1), Sample("node-2", first.TakenAt, cpu: 1), Sample("Node-1", first.TakenAt, cpu: 1)];
        foreach (var sample in others)
        {
            await store.WriteNodeSampleAsync(sample, Ct);
            expected.Add(sample);
        }

        ShouldMatchAll(await store.GetNodeSamplesAsync(_everything, Ct), expected, resolution, "the samples of another time or another node, stored beside it");
    }

    public static async Task InvalidArguments_AreRefusedWithTheDocumentedException_AndNothingIsStoredOrRemovedAsync(IJobStore store, TimeSpan resolution)
    {
        var valid = Sample("node-1", _at);
        await store.WriteNodeSampleAsync(valid, Ct);

        foreach (var (kind, sample, thrown) in InvalidSamples())
        {
            var exception = (await FluentActions.Awaiting(() => store.WriteNodeSampleAsync(sample!, Ct)).Should().ThrowAsync<ArgumentException>("{0} is refused", kind)).Which;
            exception.Should().BeOfType(thrown, "{0} is refused with the documented exception", kind);
            exception.ParamName.Should().Be("sample", kind);
        }

        foreach (var maxCount in new[] { 0, -1, int.MinValue })
        {
            var exception = (await FluentActions.Awaiting(() => store.RemoveNodeSamplesAsync(_at.AddDays(1), maxCount, Ct))
                .Should().ThrowAsync<ArgumentOutOfRangeException>("a removal of at most {0} samples is refused", maxCount)).Which;
            exception.ParamName.Should().Be("maxCount");
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var fresh = Sample("node-2", _at);
        await FluentActions.Awaiting(() => store.WriteNodeSampleAsync(fresh, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetNodeSamplesAsync(_everything, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.RemoveNodeSamplesAsync(_at.AddDays(1), 10, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        ShouldMatchAll(await store.GetNodeSamplesAsync(_everything, Ct), [valid], resolution, "the one valid sample, after every refused or cancelled call");
    }

    public static async Task ARemoval_RemovesOnlySamplesTakenBeforeItsTime_AtMostItsCountPerCall_AndCountsThemAsync(IJobStore store, TimeSpan resolution)
    {
        var before = _at.AddSeconds(5);
        var samples = new List<NodeSample>();
        foreach (var node in new[] { "node-a", "node-b" })
        {
            for (var second = 0; second < 10; second++)
            {
                samples.Add(second % 3 == 0 ? ClientSample(node, _at.AddSeconds(second)) : Sample(node, _at.AddSeconds(second), inFlight: second));
            }
        }

        samples.Add(Sample("node-c", before - resolution));
        samples.Add(Sample("node-c", before));
        foreach (var sample in samples)
        {
            await store.WriteNodeSampleAsync(sample, Ct);
        }

        var old = samples.Count(s => s.TakenAt < before);
        old.Should().Be(11, "five seconds of two nodes, and one sample a resolution step before the time");
        var kept = samples.Where(s => s.TakenAt >= before).ToList();

        (await store.RemoveNodeSamplesAsync(_at, 100, Ct)).Should().Be(0, "no sample was taken before the first");
        ShouldMatchAll(await store.GetNodeSamplesAsync(_everything, Ct), samples, resolution, "every sample, after a removal that found none old enough");

        // The same instant in another offset: the times are compared as instants.
        var removed = new List<int>();
        int count;
        do
        {
            count = await store.RemoveNodeSamplesAsync(before.ToOffset(TimeSpan.FromHours(-7)), 4, Ct);
            count.Should().BeInRange(0, 4, "a call removes at most the count it is given");
            removed.Add(count);
            var left = await store.GetNodeSamplesAsync(_everything, Ct);
            left.Count(s => s.TakenAt < before).Should().Be(old - removed.Sum(), "the calls so far, {0}, removed as many old samples as they counted", string.Join(", ", removed));
            ShouldMatchAll([.. left.Where(s => s.TakenAt >= before)], kept, resolution, "the samples taken at or after the time, after each call");
        }
        while (count > 0);

        removed.Should().Equal([4, 4, 3, 0], "calls of 4 remove 4 while as many old samples are left, then the rest, then none");
        ShouldMatchAll(await store.GetNodeSamplesAsync(_everything, Ct), kept, resolution, "the samples taken at or after the time, one at that very instant included");

        (await store.RemoveNodeSamplesAsync(_at.AddYears(1), int.MaxValue, Ct)).Should().Be(kept.Count, "a call may remove every old sample at once");
        (await store.GetNodeSamplesAsync(_everything, Ct)).Should().BeEmpty("every sample was taken before a year after the first");
    }

    public static async Task ASampleOfA_IsNotReadOrRemovedFromB_AndBMayHoldOneOfItsNodeAndTimeAsync(IJobStore a, IJobStore b, TimeSpan resolution)
    {
        NodeSample[] ofA = [Sample("node-1", _at), ClientSample("node-1", _at.AddSeconds(1))];
        foreach (var sample in ofA)
        {
            await a.WriteNodeSampleAsync(sample, Ct);
        }

        (await b.GetNodeSamplesAsync(_everything, Ct)).Should().BeEmpty("B holds no sample of A");
        (await b.RemoveNodeSamplesAsync(_at.AddDays(1), 100, Ct)).Should().Be(0, "B's removal finds no sample of A");
        ShouldMatchAll(await a.GetNodeSamplesAsync(_everything, Ct), ofA, resolution, "A's samples, untouched by B");

        var ofB = Sample("node-1", _at, cpu: 0.875, inFlight: 7);
        await b.WriteNodeSampleAsync(ofB, Ct);
        ShouldMatchAll(await b.GetNodeSamplesAsync(_everything, Ct), [ofB], resolution, "B's sample of A's node and time, stored in B");
        ShouldMatchAll(await a.GetNodeSamplesAsync(_everything, Ct), ofA, resolution, "A's samples, unchanged by B's of the same node and time");

        (await a.RemoveNodeSamplesAsync(_at.AddDays(1), 100, Ct)).Should().Be(2, "A's removal removes A's samples alone");
        (await a.GetNodeSamplesAsync(_everything, Ct)).Should().BeEmpty();
        ShouldMatchAll(await b.GetNodeSamplesAsync(_everything, Ct), [ofB], resolution, "B's sample, after A's removal");
    }

    public static async Task RemovalsAtOnce_RemoveEachOldSampleOnce_AndNoOtherAsync(IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        for (var round = 0; round < rounds; round++)
        {
            // Each round's samples are after every earlier round's time, so a round removes its own old ones and the one
            // the round before took at its very time; the samples a year on stay throughout.
            var start = _at.AddMinutes(round);
            var before = start.AddSeconds(30);
            for (var node = 0; node < 3; node++)
            {
                for (var second = 0; second < 10; second++)
                {
                    await store.WriteNodeSampleAsync(Sample($"node-{node}", start.AddSeconds(second)), Ct);
                }
            }

            await store.WriteNodeSampleAsync(Sample("node-0", before), Ct);
            await store.WriteNodeSampleAsync(Sample($"node-{round}", _at.AddYears(1)), Ct);
            var young = (await store.GetNodeSamplesAsync(before, Ct)).Select(s => (s.Node, s.TakenAt)).ToList();
            var old = (await store.GetNodeSamplesAsync(_everything, Ct)).Count(s => s.TakenAt < before);

            var counts = await RaceGate.RunAsync(
                callers,
                async c =>
                {
                    var on = nodes[c % nodes.Count];
                    var total = 0;
                    int count;
                    while ((count = await on.RemoveNodeSamplesAsync(before, 4, Ct)) > 0)
                    {
                        count.Should().BeLessThanOrEqualTo(4, "round {0}: a call removes at most the count it is given", round);
                        total += count;
                    }

                    return total;
                });

            counts.Sum().Should().Be(old, "round {0}: the callers removed each old sample once between them ({1})", round, string.Join(", ", counts));
            var left = await store.GetNodeSamplesAsync(_everything, Ct);
            left.Should().NotContain(s => s.TakenAt < before, "round {0}: every old sample was removed", round);
            left.Select(s => (s.Node, s.TakenAt)).Should().Equal(young, "round {0}: no sample taken at or after the time was removed", round);
        }
    }

    public static async Task WritesAtOnce_StoreEverySample_AndOneOfEachNodeAndTimeAsync(IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        var expected = new List<(string Node, DateTimeOffset TakenAt)>();
        for (var round = 0; round < rounds; round++)
        {
            // Two callers write each shared node's sample, with figures of their own, as a write retried on another
            // connection does; every caller also writes one sample of its own node.
            var takenAt = _at.AddSeconds(round);
            await RaceGate.RunAsync(
                callers,
                async c =>
                {
                    var on = nodes[c % nodes.Count];
                    await on.WriteNodeSampleAsync(Sample($"shared-{c / 2}", takenAt, inFlight: c), Ct);
                    await on.WriteNodeSampleAsync(Sample($"own-{c}", takenAt, inFlight: c), Ct);
                    return c;
                });

            expected.AddRange(Enumerable.Range(0, (callers + 1) / 2).Select(s => ($"shared-{s}", takenAt)));
            expected.AddRange(Enumerable.Range(0, callers).Select(c => ($"own-{c}", takenAt)));
            var read = await store.GetNodeSamplesAsync(_everything, Ct);
            read.Select(s => (s.Node, s.TakenAt)).Should().BeEquivalentTo(expected, "round {0}: every sample is stored, each node and time once", round);
            foreach (var shared in read.Where(s => s.TakenAt == takenAt && s.Node.StartsWith("shared-", StringComparison.Ordinal)))
            {
                var first = 2 * int.Parse(shared.Node["shared-".Length..], CultureInfo.InvariantCulture);
                shared.InFlight.Should().BeOneOf([first, first + 1], "round {0}: {1}'s sample is one of its two writers', whole", round, shared.Node);
            }
        }
    }

    /// <summary>The figures as written, the doubles bit for bit, and the time within the store's resolution of it.</summary>
    private static void ShouldMatch(NodeSample read, NodeSample expected, TimeSpan resolution, string what)
    {
        (read.Node, read.WorkingSet, read.GcHeap, read.ThreadPoolQueue, read.InFlight, read.Concurrency).Should().Be(
            (expected.Node, expected.WorkingSet, expected.GcHeap, expected.ThreadPoolQueue, expected.InFlight, expected.Concurrency), "{0} reads back as written", what);
        BitConverter.DoubleToInt64Bits(read.Cpu).Should().Be(BitConverter.DoubleToInt64Bits(expected.Cpu), "{0} keeps its processor share, {1:R}, bit for bit", what, expected.Cpu);
        read.WorkerUtilisation.HasValue.Should().Be(expected.WorkerUtilisation.HasValue, "{0} has a worker utilisation exactly when written with one", what);
        if (expected.WorkerUtilisation is { } utilisation)
        {
            BitConverter.DoubleToInt64Bits(read.WorkerUtilisation!.Value).Should().Be(
                BitConverter.DoubleToInt64Bits(utilisation), "{0} keeps its worker utilisation, {1:R}, bit for bit", what, utilisation);
        }

        read.TakenAt.Should().BeCloseTo(expected.TakenAt, resolution, "{0} keeps when it was taken", what);
    }

    /// <summary>The samples read are exactly the ones expected, ordered by node ordinally and then by time, each matching.</summary>
    private static void ShouldMatchAll(IReadOnlyList<NodeSample> read, IReadOnlyList<NodeSample> expected, TimeSpan resolution, string what)
    {
        var ordered = expected.OrderBy(s => s.Node, StringComparer.Ordinal).ThenBy(s => s.TakenAt).ToList();
        read.Select(s => s.Node).Should().Equal(ordered.Select(s => s.Node), "{0} are read ordered by node ordinally", what);
        for (var i = 0; i < ordered.Count; i++)
        {
            ShouldMatch(read[i], ordered[i], resolution, $"{what}: {ordered[i].Node} at {ordered[i].TakenAt:O}");
        }
    }

    /// <summary>Samples no store keeps, each named by what is wrong with it and what it is refused with.</summary>
    private static IReadOnlyList<(string Kind, NodeSample? Sample, Type Thrown)> InvalidSamples() =>
    [
        ("no sample", null, typeof(ArgumentNullException)),
        ("a null node", Sample(null!, _at), typeof(ArgumentNullException)),
        ("an empty node", Sample(string.Empty, _at), typeof(ArgumentException)),
        ("a node too long", Sample(new string('n', JobTransition.MaxNodeLength + 1), _at), typeof(ArgumentException)),
        ("a node with a control character", Sample("node\n1", _at), typeof(ArgumentException)),
        ("a node with a NUL character", Sample("node" + (char)0 + "1", _at), typeof(ArgumentException)),
        ("a node with leading white space", Sample(" node-1", _at), typeof(ArgumentException)),
        ("a node with trailing white space", Sample("node-1 ", _at), typeof(ArgumentException)),
        ("a node with an unpaired surrogate", Sample("node-" + (char)0xD800, _at), typeof(ArgumentException)),
        ("a negative processor share", Sample("node-1", _at, cpu: -0.01), typeof(ArgumentOutOfRangeException)),
        ("a processor share above 1", Sample("node-1", _at, cpu: 1.01), typeof(ArgumentOutOfRangeException)),
        ("a processor share that is not a number", Sample("node-1", _at, cpu: double.NaN), typeof(ArgumentOutOfRangeException)),
        ("an infinite processor share", Sample("node-1", _at, cpu: double.PositiveInfinity), typeof(ArgumentOutOfRangeException)),
        ("a negative working set", Sample("node-1", _at, workingSet: -1), typeof(ArgumentOutOfRangeException)),
        ("a negative GC heap", Sample("node-1", _at, gcHeap: -1), typeof(ArgumentOutOfRangeException)),
        ("a negative thread-pool queue", Sample("node-1", _at, threadPoolQueue: long.MinValue), typeof(ArgumentOutOfRangeException)),
        ("a negative in-flight count", Sample("node-1", _at, inFlight: -1), typeof(ArgumentOutOfRangeException)),
        ("a concurrency without a utilisation", Sample("node-1", _at, concurrency: 4, workerUtilisation: null), typeof(ArgumentException)),
        ("a utilisation without a concurrency", Sample("node-1", _at, concurrency: null, workerUtilisation: 0.5), typeof(ArgumentException)),
        ("a concurrency of 0", Sample("node-1", _at, concurrency: 0), typeof(ArgumentOutOfRangeException)),
        ("a negative concurrency", Sample("node-1", _at, concurrency: -1), typeof(ArgumentOutOfRangeException)),
        ("a negative utilisation", Sample("node-1", _at, workerUtilisation: -0.5), typeof(ArgumentOutOfRangeException)),
        ("a utilisation above 1", Sample("node-1", _at, workerUtilisation: 1.5), typeof(ArgumentOutOfRangeException)),
        ("a utilisation that is not a number", Sample("node-1", _at, workerUtilisation: double.NaN), typeof(ArgumentOutOfRangeException)),
    ];
}

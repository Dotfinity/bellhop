using Bellhop.Execution;

namespace Bellhop.Tests.Execution;

/// <summary>The smooth weighted round-robin order a worker with queue weights asks for its queues in.</summary>
public sealed class WeightedQueueOrderTests
{
    [Fact]
    [Trait("Req", "REQ-159")]
    public void WithEveryQueueClaimable_EachRunOfClaimsAsLongAsTheWeightsSum_GivesEachQueueExactlyItsWeight()
    {
        RandomCases.ForAll(30, random =>
        {
            var queues = Enumerable.Range(0, random.Next(2, 5)).Select(i => $"q{i}").ToArray();
            var weights = queues.ToDictionary(q => q, _ => random.Next(1, 7), StringComparer.Ordinal);
            var sum = weights.Values.Sum();
            var order = new WeightedQueueOrder(queues, weights);

            for (var run = 0; run < 50; run++)
            {
                var claims = new Dictionary<string, int>(StringComparer.Ordinal);
                for (var turn = 0; turn < sum; turn++)
                {
                    var queue = order.Next()[0];
                    order.Claimed(queue);
                    claims[queue] = claims.GetValueOrDefault(queue) + 1;
                }

                claims.Should().BeEquivalentTo(weights, $"run {run} of {sum} claims with weights {string.Join(", ", weights)}");
            }
        });
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    public void TheClaimsOfAQueue_AreSpreadOverTheRun_NotBunched()
    {
        var order = new WeightedQueueOrder(["a", "b", "c"], new Dictionary<string, int> { ["a"] = 5, ["b"] = 1, ["c"] = 1 });

        var claims = new List<string>();
        for (var turn = 0; turn < 7; turn++)
        {
            claims.Add(order.Next()[0]);
            order.Claimed(claims[^1]);
        }

        claims.Should().Equal("a", "a", "b", "a", "c", "a", "a");
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    public void EveryQueue_IsOfferedEachTurn_InOrderOfCredit_TiesInTheConfiguredOrder()
    {
        var order = new WeightedQueueOrder(["b", "a", "c"], new Dictionary<string, int> { ["a"] = 1, ["b"] = 1, ["c"] = 2 });

        order.Next().Should().Equal("c", "b", "a");
        order.Claimed("c");
        order.Next().Should().Equal("b", "a", "c");
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    public void ATurnWhoseClaimFoundNothing_ChangesNoCredit()
    {
        var order = new WeightedQueueOrder(["a", "b"], new Dictionary<string, int> { ["a"] = 3, ["b"] = 2 });
        order.Claimed(order.Next()[0]);
        var next = order.Next();

        for (var i = 0; i < 10; i++)
        {
            order.Next().Should().Equal(next, "an unsettled turn changed nothing");
        }

        order.Claimed("not-a-queue-of-the-worker");
        order.Next().Should().Equal(next);
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    public void AQueueWithNothingClaimable_BuildsNoCredit_WhileTheOthersShareItsTurnsByWeight()
    {
        var weights = new Dictionary<string, int> { ["a"] = 2, ["b"] = 1, ["c"] = 1 };
        var order = new WeightedQueueOrder(["a", "b", "c"], weights);

        var idle = Run(order, 600, claimable: q => q != "b");
        idle.GetValueOrDefault("b").Should().Be(0);
        idle["a"].Should().BeCloseTo(400, 4, "a and c share b's turns 2 to 1");
        idle["c"].Should().BeCloseTo(200, 4);

        var burst = Run(order, 4, claimable: _ => true);
        burst.GetValueOrDefault("b").Should().BeLessThanOrEqualTo(2, "b built no credit over the 600 turns it had nothing");

        var after = Run(order, 400, claimable: _ => true);
        after["a"].Should().BeCloseTo(200, 4);
        after["b"].Should().BeCloseTo(100, 4);
        after["c"].Should().BeCloseTo(100, 4);
    }

    // Each turn's claim lands in the first queue offered that has something claimable, as the store's claim does.
    private static Dictionary<string, int> Run(WeightedQueueOrder order, int turns, Func<string, bool> claimable)
    {
        var claims = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var turn = 0; turn < turns; turn++)
        {
            if (order.Next().FirstOrDefault(claimable) is { } queue)
            {
                order.Claimed(queue);
                claims[queue] = claims.GetValueOrDefault(queue) + 1;
            }
        }

        return claims;
    }
}

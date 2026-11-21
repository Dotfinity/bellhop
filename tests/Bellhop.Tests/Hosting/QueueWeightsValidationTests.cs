using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Hosting;

/// <summary>Queue weights, which switch a worker to weighted round-robin, checked when the host starts.</summary>
public sealed class QueueWeightsValidationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string[], Dictionary<string, int>, string> InvalidWeights => new()
    {
        {
            ["a", "b"], new() { ["a"] = 1 },
            "Bellhop:Worker:QueueWeights has no weight for queue \"b\"; with weights, give every queue the worker drains one of at least 1*"
        },
        { ["a", "b"], new() { ["a"] = 1, ["b"] = 0 }, "Bellhop:Worker:QueueWeights:b is 0; a queue's weight must be at least 1.*" },
        { ["a"], new() { ["a"] = -2 }, "Bellhop:Worker:QueueWeights:a is -2; a queue's weight must be at least 1.*" },
        {
            ["a"], new() { ["a"] = 1, ["z"] = 2 },
            "Bellhop:Worker:QueueWeights gives a weight to \"z\", which the worker does not drain; give weights only to the queues in Bellhop:Worker:Queues."
        },
        { [], new() { ["other"] = 1 }, "*no weight for queue \"default\"*" },
        { ["a"], new() { ["a"] = 1, ["bad\u0001queue"] = 1 }, "*gives a weight to a queue name that is not valid*" },
    };

    [Theory]
    [Trait("Req", "REQ-159")]
    [MemberData(nameof(InvalidWeights))]
    public async Task WeightsThatDoNotNameExactlyTheQueuesDrained_FailTheStart(string[] queues, Dictionary<string, int> weights, string message)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.UseInMemoryStore().AddWorker(o =>
        {
            o.Queues = queues;
            o.QueueWeights = weights;
        }));

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage($"*{message}*");
        host.WorkerIsRunning().Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    public async Task NullWeights_FailTheStart()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.UseInMemoryStore().AddWorker(o => o.QueueWeights = null!));

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>()
            .WithMessage("Bellhop:Worker:QueueWeights is null.*");
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    public async Task WeightsBoundFromConfiguration_SwitchTheWorkerToWeightedOrder_AndTheStartEntryShowsThem()
    {
        await using var node = await JobNode.StartAsync(
            new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)),
            worker: true,
            configuration: new Dictionary<string, string?>
            {
                ["Bellhop:Worker:Queues:0"] = "critical",
                ["Bellhop:Worker:Queues:1"] = "bulk",
                ["Bellhop:Worker:QueueWeights:critical"] = "4",
                ["Bellhop:Worker:QueueWeights:bulk"] = "1",
            });

        node.Host.Services.GetRequiredService<BellhopWorker>().Options.QueueWeights
            .Should().BeEquivalentTo(new Dictionary<string, int> { ["critical"] = 4, ["bulk"] = 1 });
        node.Logged("WorkerStarted").Should().ContainSingle().Which.Message.Should().Contain("critical (weight 4), bulk (weight 1)");
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    [Trait("Req", "INV-110")]
    public async Task NoWeights_IsStrictOrder_TheDefault_AndWeightsForTheDefaultQueueAreValid()
    {
        new BellhopWorkerOptions().QueueWeights.Should().BeEmpty();
        await using var strict = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)), worker: true);
        strict.Logged("WorkerStarted").Should().ContainSingle().Which.Message.Should().Contain("queues default with");

        await using var weighted = await JobNode.StartAsync(
            new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)),
            worker: true,
            configure: b => b.AddWorker(o => o.QueueWeights = new Dictionary<string, int> { [BellhopWorkerOptions.DefaultQueue] = 2 }));
        weighted.Logged("WorkerStarted").Should().ContainSingle().Which.Message.Should().Contain("default (weight 2)");
    }

    [Fact]
    [Trait("Req", "REQ-159")]
    public async Task AnUnreadableOrZeroWeightInConfiguration_FailsTheStart()
    {
        using var host = HostingTesting.Build(
            bellhop => bellhop.UseInMemoryStore().AddWorker(),
            new Dictionary<string, string?> { ["Bellhop:Worker:QueueWeights:default"] = "0" });

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>()
            .WithMessage("Bellhop:Worker:QueueWeights:default is 0*");
    }
}

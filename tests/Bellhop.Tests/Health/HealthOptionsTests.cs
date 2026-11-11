using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Health;

/// <summary>The health check's thresholds: their defaults, their configuration keys and the ranges the start accepts.</summary>
public sealed class HealthOptionsTests
{
    [Fact]
    [Trait("Req", "REQ-46")]
    [Trait("Req", "REQ-47")]
    [Trait("Req", "REQ-48")]
    [Trait("Req", "REQ-49")]
    [Trait("Req", "REQ-50")]
    public void NothingConfigured_GivesTheDefaults()
    {
        using var host = HostingTesting.Build();

        var options = host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;

        options.SchedulingLagThreshold.Should().Be(TimeSpan.FromSeconds(60));
        (options.DeadLetterGrowthThreshold, options.DeadLetterGrowthWindow).Should().Be((100, TimeSpan.FromMinutes(15)));
        (options.FailureThreshold, options.FailureWindow).Should().Be((50, TimeSpan.FromMinutes(5)));
        options.MinNodesAlive.Should().Be(1);
        options.HealthyAfterPasses.Should().Be(3);
        host.Services.GetRequiredService<IStartupValidator>().Validate();
    }

    [Fact]
    [Trait("Req", "REQ-46")]
    [Trait("Req", "REQ-47")]
    [Trait("Req", "REQ-48")]
    [Trait("Req", "REQ-49")]
    [Trait("Req", "REQ-50")]
    [Trait("Req", "TECH-10")]
    public void ThresholdsUnderTheBellhopSection_AreBound()
    {
        using var host = HostingTesting.Build(configuration: new Dictionary<string, string?>
        {
            ["Bellhop:SchedulingLagThreshold"] = "00:00:10",
            ["Bellhop:DeadLetterGrowthThreshold"] = "10",
            ["Bellhop:DeadLetterGrowthWindow"] = "00:05:00",
            ["Bellhop:FailureThreshold"] = "5",
            ["Bellhop:FailureWindow"] = "00:01:00",
            ["Bellhop:MinNodesAlive"] = "2",
            ["Bellhop:HealthyAfterPasses"] = "5",
        });

        var options = host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;

        options.SchedulingLagThreshold.Should().Be(TimeSpan.FromSeconds(10));
        (options.DeadLetterGrowthThreshold, options.DeadLetterGrowthWindow).Should().Be((10, TimeSpan.FromMinutes(5)));
        (options.FailureThreshold, options.FailureWindow).Should().Be((5, TimeSpan.FromMinutes(1)));
        options.MinNodesAlive.Should().Be(2);
        options.HealthyAfterPasses.Should().Be(5);
    }

    [Theory]
    [Trait("Req", "REQ-46")]
    [Trait("Req", "REQ-47")]
    [Trait("Req", "REQ-48")]
    [Trait("Req", "REQ-49")]
    [Trait("Req", "REQ-50")]
    [Trait("Req", "TECH-10")]
    [InlineData("SchedulingLagThreshold", "00:00:00.9999999", "Bellhop:SchedulingLagThreshold is 00:00:00.9999999; it must be at least 1 second.*00:01:00*60-second default.")]
    [InlineData("SchedulingLagThreshold", "1.00:00:00.0000001", "Bellhop:SchedulingLagThreshold is 1.00:00:00.0000001; it must be at most 1 day.*write 00:01:00 for 60 seconds.")]
    [InlineData("DeadLetterGrowthThreshold", "-1", "Bellhop:DeadLetterGrowthThreshold is -1; it must be from 0 to 100000.*default of 100.")]
    [InlineData("DeadLetterGrowthThreshold", "100001", "Bellhop:DeadLetterGrowthThreshold is 100001; it must be from 0 to 100000.*")]
    [InlineData("DeadLetterGrowthWindow", "00:00:00", "Bellhop:DeadLetterGrowthWindow is 00:00:00; it must be at least 1 second.*15-minute default.")]
    [InlineData("DeadLetterGrowthWindow", "2.00:00:00", "Bellhop:DeadLetterGrowthWindow is 2.00:00:00; it must be at most 1 day.*")]
    [InlineData("FailureThreshold", "-1", "Bellhop:FailureThreshold is -1; it must be from 0 to 100000.*default of 50.")]
    [InlineData("FailureThreshold", "100001", "Bellhop:FailureThreshold is 100001; it must be from 0 to 100000.*")]
    [InlineData("FailureWindow", "-00:01:00", "Bellhop:FailureWindow is -00:01:00; it must be at least 1 second.*5-minute default.")]
    [InlineData("FailureWindow", "5", "Bellhop:FailureWindow is 5.00:00:00; it must be at most 1 day. A bare number is read as days*")]
    [InlineData("MinNodesAlive", "0", "Bellhop:MinNodesAlive is 0; it must be from 1 to 1000.*default of 1.")]
    [InlineData("MinNodesAlive", "1001", "Bellhop:MinNodesAlive is 1001; it must be from 1 to 1000.*")]
    [InlineData("HealthyAfterPasses", "0", "Bellhop:HealthyAfterPasses is 0; it must be from 1 to 100.*default of 3.")]
    [InlineData("HealthyAfterPasses", "101", "Bellhop:HealthyAfterPasses is 101; it must be from 1 to 100.*")]
    public async Task ThresholdOutOfRange_FailsTheHostsStart_SayingTheRange(string option, string value, string message)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { [$"Bellhop:{option}"] = value });

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage(message);

        host.Node().Store.Should().BeNull("validation fails before the node does anything");
    }

    [Theory]
    [Trait("Req", "REQ-46")]
    [Trait("Req", "REQ-47")]
    [Trait("Req", "REQ-48")]
    [Trait("Req", "REQ-49")]
    [Trait("Req", "REQ-50")]
    [InlineData("SchedulingLagThreshold", "00:00:01")]
    [InlineData("SchedulingLagThreshold", "1.00:00:00")]
    [InlineData("DeadLetterGrowthThreshold", "0")]
    [InlineData("DeadLetterGrowthThreshold", "100000")]
    [InlineData("DeadLetterGrowthWindow", "00:00:01")]
    [InlineData("FailureThreshold", "0")]
    [InlineData("FailureThreshold", "100000")]
    [InlineData("FailureWindow", "1.00:00:00")]
    [InlineData("MinNodesAlive", "1")]
    [InlineData("MinNodesAlive", "1000")]
    [InlineData("HealthyAfterPasses", "1")]
    [InlineData("HealthyAfterPasses", "100")]
    public void ThresholdAtTheEdgeOfItsRange_IsAccepted(string option, string value)
    {
        using var host = HostingTesting.Build(configuration: new Dictionary<string, string?> { [$"Bellhop:{option}"] = value });

        host.Services.GetRequiredService<IStartupValidator>().Validate();
    }
}

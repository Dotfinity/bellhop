using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Hosting;

/// <summary>ShutdownTimeout: its default, where it is set and which setting wins, and the values refused.</summary>
public sealed class ShutdownSettingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-28")]
    public void ShutdownTimeout_IsThirtySecondsByDefault()
    {
        using var host = HostingTesting.Build();

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.ShutdownTimeout.Should().Be(TimeSpan.FromSeconds(30));
        new BellhopOptions().ShutdownTimeout.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Theory]
    [Trait("Req", "REQ-28")]
    [Trait("Req", "REQ-17")]
    [Trait("Req", "TECH-10")]
    [InlineData("00:00:05", null, 5)]
    [InlineData(null, 7, 7)]
    [InlineData("00:00:05", 7, 7)]
    public void ShutdownTimeout_IsBoundFromTheBellhopSection_AndAValueSetInCodeWins(string? configured, int? inCode, int expectedSeconds)
    {
        using var host = HostingTesting.Build(
            bellhop =>
            {
                if (inCode is { } seconds)
                {
                    bellhop.Configure(o => o.ShutdownTimeout = TimeSpan.FromSeconds(seconds));
                }
            },
            configured is null ? null : new Dictionary<string, string?> { ["Bellhop:ShutdownTimeout"] = configured });

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.ShutdownTimeout.Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Theory]
    [Trait("Req", "REQ-28")]
    [Trait("Req", "REQ-9")]
    [InlineData("00:00:00", "Bellhop:ShutdownTimeout is 00:00:00; it must be at least 1 second.*00:00:30*30-second default.")]
    [InlineData("00:00:00.9999999", "Bellhop:ShutdownTimeout is 00:00:00.9999999; it must be at least 1 second.*")]
    [InlineData("-00:00:30", "Bellhop:ShutdownTimeout is -00:00:30; it must be at least 1 second.*")]
    [InlineData("1.00:00:00.0000001", "Bellhop:ShutdownTimeout is 1.00:00:00.0000001; it must be at most 1 day.*00:00:30 for 30 seconds.")]
    public async Task ShutdownTimeoutOutOfRange_FailsTheHostsStart_SayingTheRange(string value, string message)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { ["Bellhop:ShutdownTimeout"] = value });

        await FluentActions.Awaiting(() => host.StartAsync(Ct))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage(message);

        host.Node().Store.Should().BeNull("validation fails before the node does anything");
    }

    [Theory]
    [Trait("Req", "REQ-28")]
    [InlineData(1)]
    [InlineData(86_400)]
    public async Task ShutdownTimeoutAtTheEdgeOfItsRange_IsAccepted(int seconds)
    {
        using var host = HostingTesting.Build(
            bellhop => bellhop.AddClient(),
            new Dictionary<string, string?> { ["Bellhop:ShutdownTimeout"] = TimeSpan.FromSeconds(seconds).ToString("c", CultureInfo.InvariantCulture) });

        await host.StartAsync(Ct);
        await host.StopAsync(Ct);

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.ShutdownTimeout.Should().Be(TimeSpan.FromSeconds(seconds));
    }
}

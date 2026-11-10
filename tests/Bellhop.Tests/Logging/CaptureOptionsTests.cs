using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Logging;

/// <summary>The capture level and limit that log capture will use, by default and as configured.</summary>
public sealed class CaptureOptionsTests
{
    [Fact]
    [Trait("Req", "REQ-108")]
    public void CaptureOptions_DefaultToInformationAndAbove_And256KBPerJob()
    {
        using var host = HostingTesting.Build();
        var options = host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;

        (options.CapturedLogLevel, options.CapturedLogLimit).Should().Be((LogLevel.Information, 256 * 1024));
    }

    [Fact]
    [Trait("Req", "REQ-108")]
    public void ConfiguredCaptureOptions_AreEffective_AndAValueSetInCodeWins()
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Bellhop:CapturedLogLevel"] = "Warning",
            ["Bellhop:CapturedLogLimit"] = "1024",
        };
        using var configured = HostingTesting.Build(configuration: configuration);
        using var inCode = HostingTesting.Build(b => b.Configure(o => o.CapturedLogLevel = LogLevel.None), configuration);

        var fromConfiguration = configured.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;
        (fromConfiguration.CapturedLogLevel, fromConfiguration.CapturedLogLimit).Should().Be((LogLevel.Warning, 1024));
        var fromCode = inCode.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;
        (fromCode.CapturedLogLevel, fromCode.CapturedLogLimit).Should().Be((LogLevel.None, 1024));
    }

    [Theory]
    [Trait("Req", "REQ-108")]
    [Trait("Req", "REQ-9")]
    [InlineData("Bellhop:CapturedLogLimit", "0", "Bellhop:CapturedLogLimit is 0; it must be at least 1.*")]
    [InlineData("Bellhop:CapturedLogLevel", "42", "Bellhop:CapturedLogLevel is 42, which is not a log level.*")]
    public async Task InvalidCaptureOptions_FailTheStart_NamingTheOptionAndTheFix(string key, string value, string message)
    {
        using var node = TestNode.Create(b => b.AddClient(), configuration: new Dictionary<string, string?> { [key] = value });

        var failure = await node.StartFailsAsync();

        failure.Should().BeOfType<OptionsValidationException>().Which.Message.Should().Match(message);
    }
}

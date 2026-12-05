using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Hosting;

/// <summary>Bellhop:Namespace: where it is read from, its default, and the names a start refuses.</summary>
public sealed class NamespaceOptionsTests
{
    private const string _rule = "it must be 1 to 32 lowercase letters a-z, digits 0-9 or underscores, starting with a letter. " +
        "Set a name such as \"orders\", the same on every node of this application, or remove it for the \"default\" default.";

    public static TheoryData<string, string> Invalid => new()
    {
        { string.Empty, "\"\"" },
        { "Orders", "\"Orders\"" },
        { "1orders", "\"1orders\"" },
        { "_orders", "\"_orders\"" },
        { "orders-eu", "\"orders-eu\"" },
        { "orders eu", "\"orders eu\"" },
        { new string('a', StoreNamespace.MaxLength + 1), $"\"{new string('a', StoreNamespace.MaxLength + 1)}\"" },
    };

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-10")]
    public void Namespace_IsDefault_WhenNothingSetsIt()
    {
        using var host = HostingTesting.Build();

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.Namespace.Should().Be(StoreNamespace.Default).And.Be("default");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-10")]
    public void Namespace_IsBound_FromBellhopNamespace()
    {
        using var host = HostingTesting.Build(configuration: new Dictionary<string, string?> { ["Bellhop:Namespace"] = "orders" });

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.Namespace.Should().Be("orders");
    }

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "REQ-17")]
    [InlineData(true)]
    [InlineData(false)]
    public void Namespace_SetInCode_WinsOverTheConfiguration(bool inBuilder)
    {
        var builder = HostingTesting.Builder(new Dictionary<string, string?> { ["Bellhop:Namespace"] = "from_configuration" });
        builder.Services.AddBellhop(bellhop =>
        {
            if (inBuilder)
            {
                bellhop.Configure(o => o.Namespace = "from_code");
            }
        });
        if (!inBuilder)
        {
            builder.Services.Configure<BellhopOptions>(o => o.Namespace = "from_code");
        }

        using var host = builder.Build();

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.Namespace.Should().Be("from_code");
    }

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-10")]
    [MemberData(nameof(Invalid))]
    public async Task AnInvalidNamespace_FromConfiguration_FailsTheStart_NamingTheKeyTheValueAndTheRule(string value, string quoted)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { ["Bellhop:Namespace"] = value });

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage($"Bellhop:Namespace is {quoted}; {_rule}");

        host.Node().Store.Should().BeNull("validation fails before the node opens a store");
        host.WorkerIsRunning().Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-10")]
    [InlineData(1)]
    [InlineData(0x7F)]
    [InlineData(0x0A)]
    public async Task ANamespaceWithAControlCharacter_SetInCode_FailsTheStart_WithoutTheRawCharacterInTheMessage(int control)
    {
        var value = "orders" + (char)control;
        using var host = HostingTesting.Build(bellhop => bellhop.Configure(o => o.Namespace = value));

        var thrown = await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage($"Bellhop:Namespace is *; {_rule}");

        thrown.Which.Message.Should().NotContain(((char)control).ToString(), "the value is quoted with its control character escaped");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-10")]
    public async Task ANullNamespace_SetInCode_FailsTheStart()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.Configure(o => o.Namespace = null!));

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage($"Bellhop:Namespace is null; {_rule}");
    }

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-10")]
    [InlineData("a")]
    [InlineData("orders_2")]
    [InlineData("abcdefghijklmnopqrstuvwxyz012345")]
    public async Task AValidNamespace_UpToTheLongest_StartsTheNode(string value)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { ["Bellhop:Namespace"] = value });

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Node().Store.Should().NotBeNull();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

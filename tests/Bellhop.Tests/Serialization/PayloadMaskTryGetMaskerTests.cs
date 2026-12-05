using System.Text.Json;
using Bellhop.Serialization;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Tests.Serialization;

/// <summary>
/// Whether a job's other texts can be masked: false when its payload may hold [Sensitive] values that cannot be told
/// apart, because the type's metadata or the payload cannot be read; true otherwise, with the masker of the values the
/// payload holds, or none when it holds none or nothing is marked.
/// </summary>
public sealed class PayloadMaskTryGetMaskerTests
{
    private const string _key = "tg-key-35d1";
    private const string _password = "tg-pw-e807";

    private static readonly PayloadMask _sensitive = new PayloadMasks(new SystemTextJsonJobSerializer()).For(typeof(SensitiveJob));

    private static string Payload => JsonSerializer.Serialize(new SensitiveJob("label", "visible-name", _key, 4321, new SensitiveLogin("visible-user", _password)));

    public static TheoryData<string, bool, string> Unreadable => new()
    {
        { "a type whose metadata could not be read", true, Payload },
        { "a type whose metadata could not be read, with an empty object", true, "{}" },
        { "a payload that is not JSON", false, $"ApiKey={_key}" },
        { "a payload cut short", false, $"{{\"ApiKey\":\"{_key}\"" },
        { "an empty payload", false, "" },
    };

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Unreadable))]
    public void APayloadWhoseValuesCannotBeToldApart_GivesFalse_AndNoMasker(string what, bool unreadableType, string payload)
    {
        var mask = unreadableType ? PayloadMask.Unreadable : _sensitive;

        var maskable = mask.TryGetMasker(payload, out var masker);

        maskable.Should().BeFalse(what);
        masker.Should().BeNull(what);
    }

    public static TheoryData<string, bool, string> NothingToMask => new()
    {
        { "a type with nothing marked, whatever its payload", true, "not JSON at all" },
        { "a payload whose marked members are empty, null or missing", false, """{"Label":"l","ApiKey":"","Login":null}""" },
    };

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(NothingToMask))]
    public void APayloadWithNoValueToMask_GivesTrue_AndNoMasker(string what, bool nothingMarked, string payload)
    {
        var mask = nothingMarked ? PayloadMask.None : _sensitive;

        var maskable = mask.TryGetMasker(payload, out var masker);

        maskable.Should().BeTrue(what);
        masker.Should().BeNull(what);
    }

    [Fact]
    [Trait("Req", "INV-124")]
    public void APayloadHoldingValues_GivesTrue_AndTheMaskerOfThoseValues()
    {
        var maskable = _sensitive.TryGetMasker(Payload, out var masker);

        maskable.Should().BeTrue();
        masker.Should().NotBeNull();
        masker!.Mask($"key {_key}, password {_password}, account 4321, user visible-user").Should().Be(
            "key ***, password ***, account ***, user visible-user", "the masker masks the payload's values and nothing else");
    }

    [Fact]
    [Trait("Req", "INV-124")]
    public void ANullPayload_Throws()
    {
        var act = () => _sensitive.TryGetMasker(null!, out _);

        act.Should().Throw<ArgumentNullException>();
    }
}

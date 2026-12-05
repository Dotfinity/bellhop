using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Bellhop.Attributes;
using Bellhop.Serialization;

namespace Bellhop.Tests.Serialization;

/// <summary>
/// A [JsonExtensionData] member's entries are written as members of the type's own object, under names the type does not
/// declare, so marking it [Sensitive] makes the job type's mask Unreadable: the dashboard shows the notice instead of the
/// payload, and no other text of the job can be masked. An unmarked extension-data member leaves the mask as it was.
/// Read from a JsonSerializerContext's metadata and from reflection-based metadata.
/// </summary>
public sealed class ExtensionDataMaskTests
{
    private const string _sourceGenerated = "a JsonSerializerContext";
    private const string _reflection = "reflection-based metadata";

    public static TheoryData<string> Serializers => new() { _sourceGenerated, _reflection };

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void AJobTypeThatMarksItsExtensionDataMember_IsUnreadable_SoTheDashboardShowsTheNotice_AndNoOtherTextCanBeMasked(string how)
    {
        var job = new MarkedExtras { Name = "shown", Extras = Extras("apiKey", "extra-secret") };

        AssertUnreadable<MarkedExtras>(how, job);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void AJobTypeReachingATypeThatMarksItsExtensionDataMember_IsUnreadable(string how)
    {
        var job = new ReachesMarkedExtras { Name = "shown", Inner = new MarkedExtras { Name = "inner", Extras = Extras("apiKey", "inner-secret") } };

        AssertUnreadable<ReachesMarkedExtras>(how, job);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void AnUnmarkedExtensionDataMember_KeepsTheTypesMask_ItsMarkedMembersMasked_AndTheEntriesShown(string how)
    {
        var serializer = Serializer(how);
        var stored = serializer.Serialize(new UnmarkedExtras { Name = "shown", Token = "token-secret", Extras = Extras("note", "extra-shown") }, typeof(UnmarkedExtras));

        var mask = new PayloadMasks(serializer).For(typeof(UnmarkedExtras));

        mask.Should().NotBeSameAs(PayloadMask.Unreadable, "only a marked extension-data member makes the type unreadable");
        var masked = mask.MaskJson(stored);
        JsonNode.DeepEquals(JsonNode.Parse(masked), JsonNode.Parse("""{"Name":"shown","Token":"***","note":"extra-shown"}"""))
            .Should().BeTrue("the marked member is masked and the entries are shown ({0}): {1}", how, masked);
        mask.TryGetMasker(stored, out var masker).Should().BeTrue();
        masker!.Mask("token-secret and extra-shown").Should().Be("*** and extra-shown");
    }

    private static void AssertUnreadable<T>(string how, T job)
        where T : notnull
    {
        var serializer = Serializer(how);
        var stored = serializer.Serialize(job, typeof(T));

        var mask = new PayloadMasks(serializer).For(typeof(T));

        mask.Should().BeSameAs(PayloadMask.Unreadable, "the entries cannot be told apart from the type's own members by name ({0})", how);
        mask.MaskJson(stored).Should().Be(PayloadMask.UnreadablePayload, "the dashboard shows the notice instead of the payload");
        mask.TryGetMasker(stored, out var masker).Should().BeFalse("no other text of the job can be masked, so the dashboard shows the notice for each");
        masker.Should().BeNull();
    }

    private static Dictionary<string, JsonElement> Extras(string name, string value) =>
        new(StringComparer.Ordinal) { [name] = JsonSerializer.SerializeToElement(value, ExtensionDataMaskContext.Default.String) };

    private static SystemTextJsonJobSerializer Serializer(string how) =>
        how == _sourceGenerated ? new SystemTextJsonJobSerializer(ExtensionDataMaskContext.Default) : new SystemTextJsonJobSerializer();

    public sealed class MarkedExtras
    {
        public string? Name { get; init; }

        [Sensitive]
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extras { get; set; }
    }

    public sealed class ReachesMarkedExtras
    {
        public string? Name { get; init; }

        public MarkedExtras? Inner { get; init; }
    }

    public sealed class UnmarkedExtras
    {
        public string? Name { get; init; }

        [Sensitive]
        public string? Token { get; init; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extras { get; set; }
    }
}

[JsonSerializable(typeof(ExtensionDataMaskTests.MarkedExtras))]
[JsonSerializable(typeof(ExtensionDataMaskTests.ReachesMarkedExtras))]
[JsonSerializable(typeof(ExtensionDataMaskTests.UnmarkedExtras))]
[JsonSerializable(typeof(string))]
internal sealed partial class ExtensionDataMaskContext : JsonSerializerContext;

using Bellhop.Redis.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// A notification digest's field is packed by the scripts (Parts/notify.lua) and unpacked by the store (RedisText), so
/// any subject, a NUL, a colon or a character outside the Basic Multilingual Plane in it, reads back as it was written.
/// </summary>
public sealed class DigestPackingTests(RedisServer server) : RedisTest(server)
{
    public static TheoryData<string> Subjects => new(
        "node-a",
        "",
        "queue:mail",
        "before\0after",
        "nöde-ä",
        "emoji 😀 and 𝄞",
        "\0");

    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-57")]
    [MemberData(nameof(Subjects))]
    public async Task ASubjectPackedByTheNotificationScripts_UnpacksAsItWasWritten(string subject)
    {
        // After the common part, as every script begins with it.
        var parts = Path.Combine(RepositoryFiles.ScriptsDirectory, "Parts");
        var part = await File.ReadAllTextAsync(Path.Combine(parts, "common.lua"), Ct)
            + await File.ReadAllTextAsync(Path.Combine(parts, "notify.lua"), Ct);

        var packed = (string?)await Server.AdminDatabase.ScriptEvaluateAsync(
            part + "\nreturn notifyPack(ARGV[1]) .. notifyPack(ARGV[2])", null, ["3", subject]);

        RedisText.Unpack(packed!).Should().Equal("3", subject);
    }
}

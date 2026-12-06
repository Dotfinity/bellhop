namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The ACL grants docs/redis-key-layout.md gives an operator are the ones the suite's ACL user gets, so a green run with
/// the user (<see cref="RedisTarget.Acl"/>) on a topology proves the documented grant there is enough.
/// </summary>
public sealed class AclGrantsTests
{
    private const string _documentedPrefix = "bellhop:";

    public static TheoryData<int, string, string[]> Places => new()
    {
        { 0, "a standalone server", [.. RedisAclGrants.DataServerRules(RedisTopology.Standalone, [_documentedPrefix])] },
        { 1, "the primary and replicas of a Sentinel set", [.. RedisAclGrants.DataServerRules(RedisTopology.Sentinel, [_documentedPrefix])] },
        { 2, "a Sentinel", [.. RedisAclGrants.SentinelRules] },
        { 3, "the servers of a Cluster", [.. RedisAclGrants.DataServerRules(RedisTopology.Cluster, [_documentedPrefix])] },
    };

    [Theory]
    [MemberData(nameof(Places))]
    [Trait("Req", "TECH-64")]
    public void TheDocumentedGrant_IsTheOneTheSuitesAclUserGets(int index, string place, string[] rules)
    {
        var documented = DocumentedGrants();

        documented.Should().HaveCount(Places.Count, "the document gives one ACL SETUSER per place: standalone, a Sentinel set's servers, a Sentinel, a Cluster");
        documented[index].Take(6).Should().Equal(["ACL", "SETUSER", "bellhop", "reset", "on", ">password"]);
        documented[index].Skip(6).Should().BeEquivalentTo(rules, $"the grant the document gives on {place} is the one the suite's ACL user gets there");
    }

    /// <summary>The words of each ACL SETUSER example in the document's section on an ACL user, in order.</summary>
    private static List<string[]> DocumentedGrants()
    {
        var lines = File.ReadAllText(RepositoryFiles.KeyLayoutDocument).ReplaceLineEndings("\n").Split('\n');
        var start = Array.IndexOf(lines, "### An ACL user for the store");
        start.Should().BeGreaterThan(0, "docs/redis-key-layout.md documents the grants under \"### An ACL user for the store\"");
        return
        [
            .. lines.Skip(start + 1).TakeWhile(l => !l.StartsWith('#'))
                .Where(l => l.StartsWith("ACL SETUSER ", StringComparison.Ordinal))
                .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)),
        ];
    }
}

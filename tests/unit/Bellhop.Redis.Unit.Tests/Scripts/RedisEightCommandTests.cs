using Bellhop.Redis.Scripts;

namespace Bellhop.Redis.Tests.Scripts;

/// <summary>
/// The command baseline every Redis test enforces holds none of the commands Redis 8 added and none of its built-in
/// modules' commands, so the store runs on Redis 7.2 and on servers without them: no baseline set and no embedded script
/// names one, and both the recording checks and the script checks reject each.
/// </summary>
/// <remarks>The list is taken from the Redis 8.0 to 8.12 release notes.</remarks>
public sealed class RedisEightCommandTests
{
    private const string _prefix = "p:";
    private const string _store = "10.0.0.1:5001";

    /// <summary>The prefixes of the commands of the modules Redis 8 bundles: JSON, Search, Time Series and Probabilistic.</summary>
    private static readonly string[] _modulePrefixes = ["JSON.", "FT.", "TS.", "BF.", "CF.", "CMS.", "TOPK.", "TDIGEST."];

    public static TheoryData<string> RedisEightCommands => new(
    [
        // 8.0: the hash field commands, and the vector set commands as of 8.12.
        "HGETDEL", "HGETEX", "HSETEX",
        "VADD", "VCARD", "VDIM", "VEMB", "VGETATTR", "VINFO", "VISMEMBER", "VLINKS", "VRANDMEMBER", "VRANGE", "VREM", "VSETATTR", "VSIM",

        // 8.2 to 8.6.
        "XDELEX", "XACKDEL", "MSETEX", "DELEX", "DIGEST", "HOTKEYS",

        // 8.8: arrays, INCREX, XNACK.
        "INCREX", "XNACK",
        "ARCOUNT", "ARDEL", "ARDELRANGE", "ARGET", "ARGETRANGE", "ARGREP", "ARINFO", "ARINSERT", "ARLASTITEMS", "ARLEN",
        "ARMGET", "ARMSET", "ARNEXT", "AROP", "ARRING", "ARSCAN", "ARSEEK", "ARSET",

        // 8.10.
        "HIMPORT", "BACKUP", "LMOVEM", "BLMOVEM", "SUNIONCARD", "SDIFFCARD",

        // 8.12.
        "BITRANGEINTARRAY", "SEXPIRE", "SPEXPIRE", "SEXPIREAT", "SPEXPIREAT", "STTL", "SPTTL", "SEXPIRETIME", "SPEXPIRETIME",
        "ZMOVE", "BZMOVE", "ZMOVEMEMBER", "BLESS",

        // One command of each bundled module.
        "JSON.SET", "FT.SEARCH", "FT.HYBRID", "TS.ADD", "BF.ADD", "CF.ADD", "CMS.INCRBY", "TOPK.ADD", "TDIGEST.ADD",
    ]);

    [Theory]
    [Trait("Req", "TECH-73")]
    [Trait("Req", "TECH-55")]
    [MemberData(nameof(RedisEightCommands))]
    public void RedisEightCommand_IsInNoBaselineAndNoScript_AndEveryCheckRejectsIt(string command)
    {
        Baseline().Should().NotContain(command);

        var recorded = RecordingChecks.Violations(
            [MonitorLine.Of(1, _store, "CLIENT", "SETNAME", "store-1"), MonitorLine.Of(2, _store, command, _prefix + "{_shared}:x")],
            n => n.StartsWith("store-", StringComparison.Ordinal),
            RecordingRules.ForStore(_prefix));
        recorded.Should().Contain(v => (v.StartsWith("TECH-54:", StringComparison.Ordinal) || v.StartsWith("TECH-55:", StringComparison.Ordinal))
            && v.Contains(command, StringComparison.Ordinal), "a store that sent it fails the test that ran it");
        LuaScriptChecks.Violations($"return redis.call('{command.ToLowerInvariant()}', KEYS[1])").Should().Contain(
            v => (v.StartsWith("TECH-54:", StringComparison.Ordinal) || v.StartsWith("TECH-55:", StringComparison.Ordinal))
                && v.Contains(command, StringComparison.Ordinal),
            "a script that called it fails the script checks");
    }

    [Fact]
    [Trait("Req", "TECH-73")]
    [Trait("Req", "TECH-55")]
    public void Baseline_HoldsNoModuleCommand()
    {
        Baseline().Should().NotContain(c => c.Contains('.', StringComparison.Ordinal) || _modulePrefixes.Any(p => c.StartsWith(p, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Every command the checks let the store send: the store's and the client library's sets, the scripts' data commands,
    /// and the commands every embedded script calls.
    /// </summary>
    private static HashSet<string> Baseline() =>
    [
        .. RecordingChecks.StoreCommands,
        .. RecordingChecks.ScriptCommands,
        .. RecordingChecks.ConnectionCommands,
        .. RedisScripts.All.SelectMany(s => LuaScriptChecks.Commands(s.Source)),
    ];
}

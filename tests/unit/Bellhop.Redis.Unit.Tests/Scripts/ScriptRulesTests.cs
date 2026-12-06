using System.Security.Cryptography;
using System.Text;
using Bellhop.Redis.Scripts;

namespace Bellhop.Redis.Tests.Scripts;

/// <summary>
/// The static checks of every script the store embeds (<see cref="LuaScriptChecks"/>): the commands each calls, its
/// declared keys and its Lua, and that the embedded scripts, the files under src/Bellhop.Redis/Scripts and the scripts
/// the store runs are the same, each called by the SHA1 of its source: the parts it begins with, from Scripts/Parts, then
/// its file. The checks are proved on canned sources too.
/// </summary>
public sealed class ScriptRulesTests
{
    private const string _resourcePrefix = "Bellhop.Redis.Scripts.";

    private const string _partPrefix = "Bellhop.Redis.ScriptParts.";

    private static string PartsDirectory => Path.Combine(RepositoryFiles.ScriptsDirectory, "Parts");

    public static TheoryData<string> Scripts => new(RedisScripts.All.Select(s => s.Name));

    [Theory]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-55")]
    [Trait("Req", "TECH-58")]
    [Trait("Req", "TECH-59")]
    [Trait("Req", "TECH-60")]
    [MemberData(nameof(Scripts))]
    public void EveryScript_CallsBaselineCommandsByName_GivesEveryKeyFromKeys_AndKeepsToTheCommonLua(string name)
    {
        var script = RedisScripts.All.Single(s => s.Name == name);

        LuaScriptChecks.Violations(script.Source).Should().BeEmpty();
        LuaScriptChecks.Commands(script.Source).Should().NotBeEmpty().And.OnlyContain(c => RecordingChecks.ScriptCommands.Contains(c));
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-58")]
    public void Scripts_CallTheCommandsTheyAreKnownFor()
    {
        LuaScriptChecks.Commands(RedisScripts.MigrateLayout.Source).Should().Equal("GET", "HGET", "HSET");
        LuaScriptChecks.Commands(RedisScripts.ReleaseMigrationLock.Source).Should().Equal("GET", "DEL");
        LuaScriptChecks.Commands(RedisScripts.RestoreLayout.Source).Should().Equal("HGET", "HSET");
    }

    [Fact]
    [Trait("Req", "TECH-61")]
    [Trait("Req", "TECH-60")]
    public void EmbeddedScripts_AreTheScriptsTheStoreRuns_AndTheFilesUnderScripts()
    {
        var resources = typeof(RedisScripts).Assembly.GetManifestResourceNames()
            .Where(r => r.StartsWith(_resourcePrefix, StringComparison.Ordinal) && r.EndsWith(".lua", StringComparison.Ordinal))
            .Select(r => r[_resourcePrefix.Length..^".lua".Length]);
        var files = Directory.GetFiles(RepositoryFiles.ScriptsDirectory, "*.lua").Select(Path.GetFileNameWithoutExtension);

        resources.Should().BeEquivalentTo(RedisScripts.All.Select(s => s.Name), "every embedded script is one the store runs, and the other way round");
        files.Should().BeEquivalentTo(RedisScripts.All.Select(s => s.Name), "every script file is embedded");
        Directory.GetFiles(RepositoryFiles.ScriptsDirectory).Should().OnlyContain(
            f => f.EndsWith(".lua", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal),
            "the folder holds the scripts and the C# types that run them, nothing else");
        var parts = typeof(RedisScripts).Assembly.GetManifestResourceNames()
            .Where(r => r.StartsWith(_partPrefix, StringComparison.Ordinal))
            .Select(r => r[_partPrefix.Length..^".lua".Length]);
        parts.Should().BeEquivalentTo(Directory.GetFiles(PartsDirectory).Select(Path.GetFileNameWithoutExtension), "every part file is embedded");
        parts.Should().BeEquivalentTo(RedisScripts.All.SelectMany(s => s.Parts).Distinct(), "every embedded part is one a script begins with");
        foreach (var script in RedisScripts.All)
        {
            var file = string.Concat(script.Parts.Select(p => File.ReadAllText(Path.Combine(PartsDirectory, p + ".lua"))))
                + File.ReadAllText(Path.Combine(RepositoryFiles.ScriptsDirectory, script.Name + ".lua"));
            file.ReplaceLineEndings("\n").Should().Be(script.Source, $"{script.Name} runs as its parts and its file say");
        }
    }

    [Theory]
    [Trait("Req", "TECH-61")]
    [MemberData(nameof(Scripts))]
    public void EachScript_IsCalledByTheSha1OfItsSourceWithLfLineEndings(string name)
    {
        var script = RedisScripts.All.Single(s => s.Name == name);
        using var memory = new MemoryStream();
        foreach (var resource in script.Parts.Select(p => _partPrefix + p + ".lua").Append(_resourcePrefix + name + ".lua"))
        {
            using var stream = typeof(RedisScripts).Assembly.GetManifestResourceStream(resource)!;
            stream.CopyTo(memory);
        }

        var lf = memory.ToArray().Where(b => b != (byte)'\r').ToArray();

        script.Source.Should().NotContain("\r", "a checkout with CRLF line endings must not change the SHA1");
        script.Sha1.Should().Be(Sha1(lf)).And.MatchRegex("^[0-9a-f]{40}$");
        Encoding.UTF8.GetBytes(script.Source).Should().Equal(lf);
    }

    [Fact]
    [Trait("Req", "TECH-61")]
    public void Scripts_HaveDistinctNamesAndSha1s()
    {
        RedisScripts.All.Select(s => s.Name).Should().OnlyHaveUniqueItems();
        RedisScripts.All.Select(s => s.Sha1).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-55")]
    [Trait("Req", "TECH-58")]
    [Trait("Req", "TECH-59")]
    [Trait("Req", "TECH-60")]
    [MemberData(nameof(BrokenSources))]
    public void SourceThatBreaksARule_Fails_NamingTheItem(string source, string expected)
    {
        LuaScriptChecks.Violations(source).Should().Contain(v => v.StartsWith(expected, StringComparison.Ordinal), source);
    }

    public static TheoryData<string, string> BrokenSources => new()
    {
        { "return redis.call('TIME')", "TECH-59: line 1 reads TIME" },
        { "local t = redis.pcall('time')", "TECH-59: line 1 reads TIME" },
        { "return redis.call('KEYS', '*')", "TECH-55: line 1 calls KEYS" },
        { "redis.call('XADD', KEYS[1], '*', 'f', 'v')", "TECH-55: line 1 calls XADD" },
        { "redis.call('HEXPIRE', KEYS[1], 10, 'FIELDS', 1, 'f')", "TECH-55: line 1 calls HEXPIRE" },
        { "redis.call('ZRANGEBYLEX', KEYS[1], '-', '+')", "TECH-55: line 1 calls ZRANGEBYLEX" },
        { "redis.call('SELECT', 1)", "TECH-55: line 1 calls SELECT" },
        { "redis.call('FLUSHALL')", "TECH-54: line 1 calls FLUSHALL" },
        { "redis.call('EVAL', 'return 1', 0)", "TECH-54: line 1 calls EVAL" },
        { "local c = 'GET'\nreturn redis.call(c, KEYS[1])", "TECH-54: line 2 calls redis.call with a command name that is not a string literal" },
        { "return redis.call('GET', 'bellhop:{default}:x')", "TECH-58: line 1 gives GET the key \"bellhop:{default}:x\"" },
        { "return redis.call('GET', KEYS[1] .. ':x')", "TECH-58: line 1 gives GET the key" },
        { "return redis.call('HGET', ARGV[2], 'f')", "TECH-58: line 1 gives HGET the key \"ARGV [ 2 ]\"" },
        { "return redis.call('LMOVE', KEYS[1], ARGV[1], 'LEFT', 'RIGHT')", "TECH-58: line 1 gives LMOVE the key \"ARGV [ 1 ]\"" },
        { "return redis.call('DEL', KEYS[1], ARGV[1])", "TECH-58: line 1 gives DEL the key \"ARGV [ 1 ]\"" },
        { "return redis.call('SET', KEYS[1], ARGV[2])", "TECH-54: line 1 calls SET without NX and PX" },
        { "return redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3])", "TECH-54: line 1 calls SET without NX and PX" },
        { "return bit.band(1, 2)", "TECH-60: line 1 uses bit" },
        { "return bit32.band(1, 2)", "TECH-60: line 1 uses bit32" },
        { "return cjson.encode({})", "TECH-60: line 1 uses cjson" },
        { "return cmsgpack.pack(1)", "TECH-60: line 1 uses cmsgpack" },
        { "redis.replicate_commands()", "TECH-60: line 1 uses redis.replicate_commands" },
        { "redis.setresp(3)", "TECH-60: line 1 uses redis.setresp" },
        { "return unpack(ARGV)", "TECH-60: line 1 uses unpack" },
        { "return table.unpack(ARGV)", "TECH-60: line 1 uses unpack" },
        { "setfenv(1, {})", "TECH-60: line 1 uses setfenv" },
        { "return getfenv(1)", "TECH-60: line 1 uses getfenv" },
        { "return loadstring('return 1')()", "TECH-60: line 1 uses loadstring" },
        { "return load('return 1')()", "TECH-60: line 1 uses load" },
        { "goto done\n::done::", "TECH-60: line 1 uses goto" },
        { "goto done\n::done::", "TECH-60: line 2 uses '::'" },
        { "return 7 // 2", "TECH-60: line 1 uses '//'" },
        { "return 1 & 2", "TECH-60: line 1 uses '&'" },
        { "return 1 | 2", "TECH-60: line 1 uses '|'" },
        { "return ~1", "TECH-60: line 1 uses '~'" },
        { "return 1 ~ 2", "TECH-60: line 1 uses '~'" },
        { "return 1 << 2", "TECH-60: line 1 uses '<<'" },
        { "return 4 >> 1", "TECH-60: line 1 uses '>>'" },
        { "return utf8.char(72)", "TECH-60: line 1 uses utf8" },
        { "return string.pack('i4', 1)", "TECH-60: line 1 uses string.pack" },
        { "return string.unpack('i4', ARGV[1])", "TECH-60: line 1 uses string.unpack" },
        { "return math.tointeger(ARGV[1])", "TECH-60: line 1 uses math.tointeger" },
        { "return math.type(1)", "TECH-60: line 1 uses math.type" },
        { "return 'unfinished", "TECH-60: the source cannot be read" },
    };

    [Theory]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-58")]
    [Trait("Req", "TECH-60")]
    [InlineData("-- redis.call('KEYS', '*') and bit.band in a comment\nreturn 1")]
    [InlineData("--[[ redis.call('TIME')\ncjson // ]]\nreturn 1")]
    [InlineData("--[==[ ]] still a comment: redis.call('TIME') ]==]\nreturn 1")]
    [InlineData("return 'KEYS bit cjson // & | ~ redis.call(\"TIME\")'")]
    [InlineData("return [[ goto unpack ]]")]
    [InlineData("if ARGV[1] ~= ARGV[2] then return 1 end\nreturn 0")]
    [InlineData("for i = 1, #KEYS do redis.call('DEL', KEYS[i]) end")]
    [InlineData("return redis.pcall(\"GET\", KEYS[1])")]
    [InlineData("return redis.call('PUBLISH', ARGV[2], ARGV[3])")]
    [InlineData("return redis.call('SET', KEYS[1], ARGV[2], 'NX', 'PX', ARGV[3])")]
    [InlineData("return redis.call('LMOVE', KEYS[1], KEYS[2], 'LEFT', 'RIGHT')")]
    [InlineData("return redis.call('ZRANGE', KEYS[1], ARGV[2], ARGV[3], 'BYSCORE', 'LIMIT', 0, 500)")]
    [InlineData("local n = tonumber(ARGV[1]) / 1000 .. ''\nreturn tostring(1e6) .. n")]
    [InlineData("return redis.error_reply('LOCKLOST the lock was lost')")]
    public void SourceThatKeepsTheRules_Passes(string source)
    {
        LuaScriptChecks.Violations(source).Should().BeEmpty();
    }

#pragma warning disable CA5350 // Redis names a cached script by the SHA1 of its source.
    private static string Sha1(byte[] source) => Convert.ToHexStringLower(SHA1.HashData(source));
#pragma warning restore CA5350
}

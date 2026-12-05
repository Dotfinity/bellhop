using Bellhop.Redis.Scripts;

namespace Bellhop.Redis.Tests.Scripts;

/// <summary>
/// Every script compiles under Lua 5.1 (Redis, Valkey) and Lua 5.4 (Dragonfly), so it is in their common syntax; the
/// check is shown to fail a construct only one of the two versions accepts.
/// </summary>
public sealed class LuaCompileTests(LuaCompilers lua) : IClassFixture<LuaCompilers>
{
    public static TheoryData<string, string> ScriptsAndVersions =>
        new(RedisScripts.All.SelectMany(s => new[] { (s.Name, "5.1"), (s.Name, "5.4") }));

    [Theory]
    [Trait("Req", "TECH-60")]
    [MemberData(nameof(ScriptsAndVersions))]
    public async Task EveryScript_CompilesUnderLua51AndLua54(string name, string version)
    {
        var script = RedisScripts.All.Single(s => s.Name == name);

        (await lua.CompileAsync(version, script.Source)).Should().BeNull($"{name} is in the syntax of Lua {version}");
    }

    [Theory]
    [Trait("Req", "TECH-60")]
    [InlineData("return 7 // 2", "5.1", "integer division is Lua 5.3 and later")]
    [InlineData("return 1 & 2", "5.1", "the bitwise operators are Lua 5.3 and later")]
    [InlineData("local x <const> = 1\nreturn x", "5.1", "attributes are Lua 5.4")]
    [InlineData("local goto = 1\nreturn goto", "5.4", "goto is a keyword from Lua 5.2 on")]
    [InlineData("return '\\q'", "5.4", "an unknown escape fails from Lua 5.2 on")]
    public async Task ConstructOfOneVersionOnly_FailsTheCheckUnderTheOther(string source, string failsUnder, string because)
    {
        var other = failsUnder == "5.1" ? "5.4" : "5.1";

        (await lua.CompileAsync(failsUnder, source)).Should().NotBeNull(because);
        (await lua.CompileAsync(other, source)).Should().BeNull($"Lua {other} accepts it");
    }

    [Fact]
    [Trait("Req", "TECH-60")]
    public async Task SourceThatIsNotLua_FailsUnderBoth_NamingTheProblem()
    {
        (await lua.CompileAsync("5.1", "return (")).Should().Contain("stdin:1");
        (await lua.CompileAsync("5.4", "return (")).Should().Contain("stdin:1");
    }
}

using System.Text.Encodings.Web;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The JSON text the SQL stores keep arrays and string maps in: written with each store's encoder, read back exactly,
/// and refused with the store's name where a hand-edited row holds a null the store never writes.
/// </summary>
public sealed class StoreJsonTests
{
    private static readonly StoreJson _default = new("SQLite");
    private static readonly StoreJson _relaxed = new("SQL Server", JavaScriptEncoder.UnsafeRelaxedJsonEscaping);

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    public void TheWriters_WriteArraysAndMaps_InTheOrderGiven_NullsKept()
    {
        _default.Strings(["b", null, "a"]).Should().Be("""["b",null,"a"]""");
        _default.Numbers([3L, null, -1L]).Should().Be("[3,null,-1]");
        _default.Numbers(new long[] { 3, 1 }).Should().Be("[3,1]");
        _default.Ticks([TimeSpan.FromTicks(10), TimeSpan.Zero]).Should().Be("[10,0]");
        _default.Map([new("b", "2"), new("a", "1")]).Should().Be("""{"b":"2","a":"1"}""");
        _default.Write(static writer => StoreJson.WriteStrings(writer, [])).Should().Be(StoreJson.EmptyArray);
        _default.Write(static writer => StoreJson.WriteMap(writer, [])).Should().Be(StoreJson.EmptyObject);
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    public void EachStore_WritesWithItsOwnEncoder()
    {
        _default.Strings(["<é>"]).Should().Be("""["\u003C\u00E9\u003E"]""");
        _relaxed.Strings(["<é>"]).Should().Be("""["<é>"]""");
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    public void TheReaders_ReadBackWhatTheWritersWrite()
    {
        StoreJson.ReadStrings(_relaxed.Strings(["b", null, "<é>"])).Should().Equal("b", null, "<é>");
        StoreJson.ReadNumbers(_default.Numbers([3L, null])).Should().Equal(3L, null);
        _default.ReadRequiredStrings(_default.Strings(["b", "a"])).Should().Equal("b", "a");
        _default.ReadRequiredNumbers(_default.Numbers(new long[] { 3, 1 })).Should().Equal(3L, 1L);
        _default.ReadTicks(_default.Ticks([TimeSpan.FromTicks(10)])).Should().Equal(TimeSpan.FromTicks(10));
        _default.ReadMap(_default.Map([new("b", "2"), new("a", "1")]))
            .Should().BeEquivalentTo(new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
    }

    [Theory]
    [InlineData("strings", """["a",null]""")]
    [InlineData("numbers", "[1,null]")]
    [InlineData("ticks", "[1,null]")]
    [InlineData("map", """{"a":null}""")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    public void ARequiredRead_OfANull_FailsNamingTheStore(string read, string json)
    {
        Action act = read switch
        {
            "strings" => () => _relaxed.ReadRequiredStrings(json),
            "numbers" => () => _relaxed.ReadRequiredNumbers(json),
            "ticks" => () => _relaxed.ReadTicks(json),
            _ => () => _relaxed.ReadMap(json),
        };

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("A JSON column of the Bellhop SQL Server store holds a null where the store writes none; *");
    }
}

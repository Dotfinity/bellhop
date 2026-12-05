using System.Text.Json;
using Bellhop.Http;

namespace Bellhop.Tests.Http;

/// <summary>
/// The success predicate: equals and exists judged on a JSON body through the JSONPath subset ($, .name, ['name'],
/// ["name"] and [n]), a body that is not JSON never satisfying it, and every path outside the subset refused without
/// quoting it.
/// </summary>
public sealed class HttpSuccessPredicateTests
{
    private static HttpSuccessPredicate EqualTo(string path, string text) => new() { Path = path, EqualTo = text };

    private static HttpSuccessPredicate Exists(string path, bool exists = true) => new() { Path = path, Exists = exists };

    public static TheoryData<string, string, string, bool> EqualsCases => new()
    {
        { "$.status", "ok", """{"status": "ok"}""", true },
        { "$.status", "ok", """{"status": "error"}""", false },
        { "$.status", "ok", """{"other": "ok"}""", false },
        { "$.status", "ok", "{}", false },
        { "$.status", "ok", """{"status": null}""", false },
        { "$.status", "ok", """{"Status": "ok"}""", false },
        { "$.status", "ok", """{"status": "OK"}""", false },
        { "$.status", "ok", """{"status": ["ok"]}""", false },
        { "$.status", "ok", """{"status": {"value": "ok"}}""", false },
        { "$.status", "ok", """["ok"]""", false },
        { "$.status", "ok", "﻿{\"status\": \"ok\"}", true },
        { "$.code", "200", """{"code": 200}""", true },
        { "$.code", "200", """{"code": "200"}""", true },
        { "$.code", "200", """{"code": 200.0}""", false },
        { "$.ok", "true", """{"ok": true}""", true },
        { "$.ok", "true", """{"ok": "true"}""", true },
        { "$.ok", "true", """{"ok": false}""", false },
        { "$.value", "null", """{"value": null}""", true },
        { "$", "ok", "\"ok\"", true },
        { "$.a.b", "x", """{"a": {"b": "x"}}""", true },
        { "$.a.b", "x", """{"a": "b"}""", false },
        { "$['a b']", "x", """{"a b": "x"}""", true },
        { "$[\"x\"]", "y", """{"x": "y"}""", true },
        { "$['it\\'s']", "y", """{"it's": "y"}""", true },
        { "$[\"q\\\"x\"]", "y", """{"q\"x": "y"}""", true },
        { "$['back\\\\slash']", "y", """{"back\\slash": "y"}""", true },
        { "$[0]", "first", """["first", "second"]""", true },
        { "$[1]", "first", """["first", "second"]""", false },
        { "$[2]", "first", """["first", "second"]""", false },
        { "$[0]", "first", """{"0": "first"}""", false },
        { "$.items[1].id", "7", """{"items": [{"id": 6}, {"id": 7}]}""", true },
        { "$.a-b_c1", "x", """{"a-b_c1": "x"}""", true },
        { "$.ünï", "x", """{"ünï": "x"}""", true },
    };

    public static TheoryData<string> NotJson => new("ok", "", "   ", "<html>ok</html>", """{"status": "ok"} trailing""", """{"status": "ok""");

    public static TheoryData<string?> InvalidPaths => new(
        null, "", "status", "$a", "$.", "$..status", "$.*", "$[*]", "$.items[*].id", "$[?(@.status)]", "$[-1]", "$[0:2]", "$[0,1]",
        "$['status'", "$['status]", "$[\"status'", "$[0", "$[", "$.a[", "$.a b", "$['a\\x']", "$[99999999999]", "$.status.",
        "$ .status", "$[ 0]", "$['a']x");

    [Theory]
    [Trait("Req", "TECH-114")]
    [MemberData(nameof(EqualsCases))]
    public void Equals_HoldsWhenTheValueAtThePathIsThatText(string path, string text, string body, bool holds)
    {
        var predicate = EqualTo(path, text);

        predicate.FindProblem().Should().BeNull(path);
        predicate.HoldsFor(body).Should().Be(holds, $"{path} equals {text} for {body}");
    }

    [Theory]
    [Trait("Req", "TECH-114")]
    [InlineData("""{"id": 1}""", true)]
    [InlineData("""{"id": null}""", true)]
    [InlineData("""{"id": {}}""", true)]
    [InlineData("""{"other": 1}""", false)]
    [InlineData("{}", false)]
    [InlineData("[]", false)]
    public void Exists_HoldsExactlyWhenThePathIsPresent_AndFalse_ExactlyWhenItIsAbsent(string body, bool present)
    {
        Exists("$.id").HoldsFor(body).Should().Be(present, body);
        Exists("$.id", exists: false).HoldsFor(body).Should().Be(!present, body);
    }

    [Theory]
    [Trait("Req", "TECH-114")]
    [MemberData(nameof(NotJson))]
    public void ABodyThatIsNotJson_SatisfiesNoPredicate(string body)
    {
        EqualTo("$.status", "ok").HoldsFor(body).Should().BeFalse();
        Exists("$.status").HoldsFor(body).Should().BeFalse();
        Exists("$.status", exists: false).HoldsFor(body).Should().BeFalse("a body that is not JSON never satisfies the rule, absent or not");
    }

    [Theory]
    [Trait("Req", "TECH-114")]
    [MemberData(nameof(InvalidPaths))]
    public void APathOutsideTheSubset_IsRefused(string? path) =>
        EqualTo(path!, "ok").FindProblem().Should().StartWith("The success predicate's path is not valid.");

    [Theory]
    [Trait("Req", "TECH-114")]
    [InlineData("$")]
    [InlineData("$.status")]
    [InlineData("$['a b']")]
    [InlineData("$[\"x\"]")]
    [InlineData("$[0]")]
    [InlineData("$.a.b[2]['c'][\"d\"]")]
    [InlineData("$[2147483647]")]
    public void APathInTheSubset_IsAccepted(string path) => EqualTo(path, "ok").FindProblem().Should().BeNull();

    [Fact]
    [Trait("Req", "TECH-114")]
    public void APath_OfAtMost1000Characters_AndAtMost100Segments_IsAccepted_AndOneLonger_Refused()
    {
        var hundred = "$" + string.Concat(Enumerable.Repeat(".a", 100));
        var longest = "$." + new string('a', 998);

        EqualTo(hundred, "x").FindProblem().Should().BeNull();
        EqualTo(longest, "x").FindProblem().Should().BeNull();
        EqualTo(hundred + ".a", "x").FindProblem().Should().Contain("more than 100 segments");
        EqualTo(longest + "a", "x").FindProblem().Should().Contain("at most 1000");
    }

    [Fact]
    [Trait("Req", "TECH-114")]
    public void APredicate_SetsExactlyOneOfEqualsAndExists()
    {
        new HttpSuccessPredicate { Path = "$.status" }.FindProblem().Should().Contain("neither equals nor exists");
        new HttpSuccessPredicate { Path = "$.status", EqualTo = "ok", Exists = true }.FindProblem().Should().Contain("both equals and exists");
    }

    [Fact]
    [Trait("Req", "TECH-114")]
    public void AProblem_NeverQuotesThePath()
    {
        const string secret = "token-4f2a9c";

        foreach (var path in new[] { $"$.{secret}*", $"$['{secret}", $"$..{secret}", $"{secret}", $"$[?(@.{secret})]" })
        {
            EqualTo(path, "ok").FindProblem().Should().NotBeNull(path).And.NotContain(secret);
        }
    }

    [Fact]
    [Trait("Req", "TECH-114")]
    public void InJson_ThePredicateIsWrittenWithPathEqualsAndExists_WhateverTheNamingPolicy()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper };

        var json = JsonSerializer.Serialize(new HttpSuccessPredicate { Path = "$.status", EqualTo = "ok" }, options);
        var read = JsonSerializer.Deserialize<HttpSuccessPredicate>("""{"path": "$.id", "exists": true}""", options)!;

        json.Should().Be("""{"path":"$.status","equals":"ok","exists":null}""");
        (read.Path, read.EqualTo, read.Exists).Should().Be(("$.id", (string?)null, (bool?)true));
    }
}

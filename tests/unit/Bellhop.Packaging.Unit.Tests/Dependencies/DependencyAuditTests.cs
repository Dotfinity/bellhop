using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bellhop.Packaging.Tests.Dependencies;

public sealed class DependencyAuditTests
{
    private const string _microsoft = "Microsoft";

    [Theory]
    [Trait("Req", "TECH-52")]
    [InlineData("3.4.20")]
    [InlineData("3.4.35")]
    [InlineData("3.5.0")]
    [InlineData("4.0.1")]
    public void StackExchangeRedisFrom3_4_20_WithItsOwnDependencies_InTheRedisStore_Passes(string version)
    {
        var assets = WithVersion(
            Assets(
                direct: ["StackExchange.Redis"],
                packages: new()
                {
                    ["StackExchange.Redis"] = ["RESPite", "System.IO.Hashing", "Microsoft.Extensions.Logging.Abstractions"],
                    ["RESPite"] = [],
                    ["System.IO.Hashing"] = [],
                    ["Microsoft.Extensions.Logging.Abstractions"] = [],
                }),
            "StackExchange.Redis",
            version);

        DependencyAudit.RedisClientViolations(Read(assets)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-52")]
    [InlineData("3.4.19")]
    [InlineData("3.4.20-preview.1")]
    [InlineData("2.8.58")]
    public void StackExchangeRedisBelow3_4_20_InTheRedisStore_Fails(string version)
    {
        var assets = WithVersion(Assets(direct: ["StackExchange.Redis"], packages: new() { ["StackExchange.Redis"] = [] }), "StackExchange.Redis", version);

        DependencyAudit.RedisClientViolations(Read(assets)).Should().ContainSingle()
            .Which.Should().Be($"TECH-52: Bellhop.Redis resolves StackExchange.Redis {version}, below 3.4.20.");
    }

    [Fact]
    [Trait("Req", "TECH-52")]
    public void RedisStoreWithoutStackExchangeRedis_Fails()
    {
        var assets = Assets(direct: ["Microsoft.Extensions.Logging.Abstractions"], packages: new() { ["Microsoft.Extensions.Logging.Abstractions"] = [] });

        DependencyAudit.RedisClientViolations(Read(assets)).Should().ContainSingle()
            .Which.Should().Contain("does not depend on StackExchange.Redis");
    }

    [Theory]
    [Trait("Req", "TECH-52")]
    [InlineData("3.4.35", "3.4.35")]
    [InlineData("[3.4.35, )", "3.4.35")]
    [InlineData("[3.4.20,4.0.0)", "3.4.20")]
    [InlineData("(3.4.20, )", "3.4.20")]
    [InlineData("[3.4.35]", "3.4.35")]
    [InlineData("(, 4.0.0)", null)]
    public void LowerBound_IsTheRangesMinimum(string range, string? lower)
    {
        DependencyAudit.LowerBound(range).Should().Be(lower);
    }

    private static string WithVersion(string assets, string id, string version) =>
        assets.Replace($"\"{id}/1.0.0\"", $"\"{id}/{version}\"", StringComparison.Ordinal);

    private static RuntimeDependencies Read(string assets) =>
        DependencyAudit.ReadRuntimeDependencies(assets, (_, _) => _microsoft);

    private static string Assets(
        string[] direct,
        Dictionary<string, string[]> packages,
        string[]? privateDirect = null,
        Dictionary<string, string[]>? projects = null,
        string[]? frameworkReferences = null,
        Dictionary<string, string[]>? projectFrameworkReferences = null)
    {
        var target = new JsonObject();
        foreach (var (id, children) in packages)
        {
            target[$"{id}/1.0.0"] = Entry("package", children);
        }

        foreach (var (id, children) in projects ?? [])
        {
            var entry = Entry("project", children);
            if (projectFrameworkReferences?.TryGetValue(id, out var inherited) == true)
            {
                entry["frameworkReferences"] = new JsonArray(inherited.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
            }

            target[$"{id}/0.1.0"] = entry;
        }

        var dependencies = new JsonObject();
        foreach (var id in direct)
        {
            var dependency = new JsonObject { ["target"] = "Package", ["version"] = "[1.0.0, )" };
            if (privateDirect?.Contains(id) == true)
            {
                dependency["suppressParent"] = "All";
            }

            dependencies[id] = dependency;
        }

        var references = new JsonObject();
        foreach (var reference in frameworkReferences ?? ["Microsoft.NETCore.App"])
        {
            references[reference] = new JsonObject { ["privateAssets"] = "none" };
        }

        var root = new JsonObject
        {
            ["version"] = 3,
            ["targets"] = new JsonObject { ["net10.0"] = target },
            ["packageFolders"] = new JsonObject(),
            ["project"] = new JsonObject
            {
                ["frameworks"] = new JsonObject
                {
                    ["net10.0"] = new JsonObject { ["dependencies"] = dependencies, ["frameworkReferences"] = references },
                },
            },
        };

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

        static JsonObject Entry(string type, string[] children)
        {
            var map = new JsonObject();
            foreach (var child in children)
            {
                map[child] = "1.0.0";
            }

            return new JsonObject { ["type"] = type, ["dependencies"] = map };
        }
    }
}

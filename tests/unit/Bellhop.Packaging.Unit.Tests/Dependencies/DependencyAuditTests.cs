using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bellhop.Packaging.Tests.Dependencies;

public sealed class DependencyAuditTests
{
    private const string _microsoft = "Microsoft";

    [Fact]
    [Trait("Req", "TECH-8")]
    [Trait("Req", "TECH-9")]
    public void ExtensionsAndMicrosoftBclPackages_AreAllowedInTheCore()
    {
        var assets = Assets(
            direct: ["Microsoft.Extensions.Http"],
            packages: new()
            {
                ["Microsoft.Extensions.Http"] = ["Microsoft.Extensions.Options", "System.Diagnostics.DiagnosticSource"],
                ["Microsoft.Extensions.Options"] = [],
                ["System.Diagnostics.DiagnosticSource"] = [],
            });

        DependencyAudit.CoreViolations(Read(assets)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-8")]
    [InlineData("Npgsql")]
    [InlineData("StackExchange.Redis")]
    [InlineData("Newtonsoft.Json")]
    public void ProviderClientOrThirdPartyPackageInTheCore_Fails(string id)
    {
        var assets = Assets(direct: [id], packages: new() { [id] = [] });

        DependencyAudit.CoreViolations(Read(assets)).Should().ContainSingle().Which.Should().StartWith("TECH-8").And.Contain(id);
    }

    [Fact]
    [Trait("Req", "TECH-8")]
    public void ThirdPartyPackageReachedTransitively_Fails()
    {
        var assets = Assets(
            direct: ["Microsoft.Extensions.Caching.Abstractions"],
            packages: new()
            {
                ["Microsoft.Extensions.Caching.Abstractions"] = ["Pipelines.Sockets.Unofficial"],
                ["Pipelines.Sockets.Unofficial"] = [],
            });

        DependencyAudit.CoreViolations(Read(assets)).Should().ContainSingle().Which.Should().Contain("Pipelines.Sockets.Unofficial");
    }

    [Fact]
    [Trait("Req", "TECH-8")]
    public void SystemPackageNotPublishedByMicrosoft_Fails()
    {
        var assets = Assets(direct: ["System.Linq.Dynamic.Core"], packages: new() { ["System.Linq.Dynamic.Core"] = [] });

        var violations = DependencyAudit.CoreViolations(DependencyAudit.ReadRuntimeDependencies(assets, (_, _) => "ZZZ Projects"));

        violations.Should().ContainSingle().Which.Should().Contain("System.Linq.Dynamic.Core");
    }

    [Fact]
    [Trait("Req", "TECH-8")]
    public void PrivateDevelopmentDependency_IsNotAudited()
    {
        var assets = Assets(direct: ["Some.Analyzer"], privateDirect: ["Some.Analyzer"], packages: new() { ["Some.Analyzer"] = [] });

        DependencyAudit.CoreViolations(Read(assets)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-9")]
    [InlineData("Microsoft.AspNetCore.Http.Abstractions")]
    [InlineData("Microsoft.EntityFrameworkCore")]
    [InlineData("Microsoft.EntityFrameworkCore.Relational")]
    public void AspNetCoreOrEfCorePackageInTheCore_Fails(string id)
    {
        var assets = Assets(direct: [id], packages: new() { [id] = [] });

        DependencyAudit.CoreViolations(Read(assets)).Should().ContainSingle().Which.Should().StartWith("TECH-9");
    }

    [Fact]
    [Trait("Req", "TECH-9")]
    public void AspNetCoreFrameworkReferenceInTheCore_Fails()
    {
        var assets = Assets(direct: [], packages: [], frameworkReferences: ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"]);

        DependencyAudit.CoreViolations(Read(assets)).Should().ContainSingle().Which.Should().Contain("Microsoft.AspNetCore.App");
    }

    [Fact]
    [Trait("Req", "TECH-9")]
    public void AspNetCoreFrameworkReferenceInheritedFromAProjectReference_Fails()
    {
        var assets = Assets(
            direct: [],
            packages: [],
            projects: new() { ["Bellhop.Web"] = [] },
            projectFrameworkReferences: new() { ["Bellhop.Web"] = ["Microsoft.AspNetCore.App"] });

        DependencyAudit.CoreViolations(Read(assets)).Should().ContainSingle().Which.Should().StartWith("TECH-9").And.Contain("Microsoft.AspNetCore.App");
    }

    [Fact]
    [Trait("Req", "TECH-8")]
    public void OtherFrameworkReferenceInTheCore_Fails()
    {
        var assets = Assets(direct: [], packages: [], frameworkReferences: ["Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App"]);

        DependencyAudit.CoreViolations(Read(assets)).Should().ContainSingle().Which.Should().StartWith("TECH-8").And.Contain("Microsoft.WindowsDesktop.App");
    }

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

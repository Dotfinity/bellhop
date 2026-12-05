using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bellhop.Packaging.Tests.Dependencies;

public sealed class DependencyAuditTests
{
    private const string Microsoft = "Microsoft";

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
    [Trait("Req", "TECH-51")]
    [InlineData("DistributedLock")]
    [InlineData("DistributedLock.Postgres")]
    [InlineData("DistributedLock.Core")]
    public void DistributedLockReachedTransitively_FailsForAnyFirstPartyPackage(string id)
    {
        var assets = Assets(
            direct: ["Npgsql.Helpers"],
            packages: new() { ["Npgsql.Helpers"] = [id], [id] = [] });

        DependencyAudit.LockLibraryViolations("Bellhop.PostgreSql", Read(assets)).Should().ContainSingle().Which.Should().Contain(id);
    }

    [Fact]
    [Trait("Req", "TECH-51")]
    public void ProjectReferencesAreFollowed()
    {
        var assets = Assets(
            direct: [],
            packages: new() { ["DistributedLock.Core"] = [] },
            projects: new() { ["Bellhop"] = ["DistributedLock.Core"] });

        DependencyAudit.LockLibraryViolations("Bellhop.PostgreSql", Read(assets)).Should().ContainSingle();
    }

    [Theory]
    [Trait("Req", "TECH-36")]
    [Trait("Req", "TECH-48")]
    [InlineData("Microsoft.EntityFrameworkCore")]
    [InlineData("Microsoft.EntityFrameworkCore.Relational")]
    [InlineData("Npgsql.EntityFrameworkCore.PostgreSQL")]
    [InlineData("Dapper")]
    [InlineData("Dapper.Contrib")]
    [InlineData("Dapper.StrongName")]
    public void EfCoreOrDapperInAStorePackage_Fails(string id)
    {
        var assets = Assets(direct: ["Npgsql", id], packages: new() { ["Npgsql"] = [], [id] = [] });

        DependencyAudit.DataAccessViolations("Bellhop.PostgreSql", Read(assets))
            .Should().ContainSingle().Which.Should().StartWith("TECH-36 TECH-48").And.Contain(id);
    }

    [Theory]
    [Trait("Req", "TECH-36")]
    [Trait("Req", "TECH-48")]
    [InlineData("Microsoft.EntityFrameworkCore.Relational")]
    [InlineData("Dapper")]
    public void EfCoreOrDapperReachedTransitively_Fails(string id)
    {
        var assets = Assets(
            direct: ["Npgsql.Helpers"],
            packages: new() { ["Npgsql.Helpers"] = [id], [id] = [] });

        DependencyAudit.DataAccessViolations("Bellhop.PostgreSql", Read(assets)).Should().ContainSingle().Which.Should().Contain(id);
    }

    [Fact]
    [Trait("Req", "TECH-36")]
    [Trait("Req", "TECH-48")]
    public void EfCoreReachedThroughAProjectReference_Fails()
    {
        var assets = Assets(
            direct: [],
            packages: new() { ["Microsoft.EntityFrameworkCore"] = [] },
            projects: new() { ["Bellhop"] = ["Microsoft.EntityFrameworkCore"] });

        DependencyAudit.DataAccessViolations("Bellhop.PostgreSql", Read(assets)).Should().ContainSingle();
    }

    [Theory]
    [Trait("Req", "TECH-49")]
    [Trait("Req", "TECH-48")]
    [InlineData("Microsoft.EntityFrameworkCore")]
    [InlineData("Microsoft.EntityFrameworkCore.Relational")]
    [InlineData("Microsoft.EntityFrameworkCore.Abstractions")]
    [InlineData("Microsoft.EntityFrameworkCore.Analyzers")]
    public void EfCoreItselfInTheEntityFrameworkCorePackage_Passes(string id)
    {
        var assets = Assets(direct: ["Microsoft.EntityFrameworkCore.Relational"], packages: new() { ["Microsoft.EntityFrameworkCore.Relational"] = [id], [id] = [] });

        DependencyAudit.DataAccessViolations("Bellhop.EntityFrameworkCore", Read(assets)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-49")]
    [Trait("Req", "TECH-36")]
    [Trait("Req", "TECH-48")]
    [InlineData("Npgsql.EntityFrameworkCore.PostgreSQL")]
    [InlineData("Microsoft.EntityFrameworkCore.SqlServer")]
    [InlineData("Microsoft.EntityFrameworkCore.Sqlite")]
    [InlineData("Microsoft.EntityFrameworkCore.InMemory")]
    [InlineData("Microsoft.EntityFrameworkCore.Design")]
    [InlineData("Dapper")]
    public void AProviderToolOrDapperInTheEntityFrameworkCorePackage_Fails(string id)
    {
        var assets = Assets(
            direct: ["Microsoft.EntityFrameworkCore.Relational", id],
            packages: new() { ["Microsoft.EntityFrameworkCore.Relational"] = [], [id] = [] });

        DependencyAudit.DataAccessViolations("Bellhop.EntityFrameworkCore", Read(assets))
            .Should().ContainSingle().Which.Should().StartWith("TECH-36 TECH-48: Bellhop.EntityFrameworkCore depends on " + id);
    }

    [Theory]
    [Trait("Req", "TECH-9")]
    [Trait("Req", "TECH-48")]
    [Trait("Req", "TECH-49")]
    [InlineData("Bellhop")]
    [InlineData("Bellhop.PostgreSql")]
    [InlineData("Bellhop.Sqlite")]
    [InlineData("Bellhop.SqlServer")]
    [InlineData("Bellhop.Dashboard")]
    [InlineData("Bellhop.Testing")]
    [InlineData("Bellhop.EntityFrameworkCore.Extras")]
    public void EfCoreItselfInAnyOtherPackage_Fails_NamingTheOnePackageThatMayReferenceIt(string packageId)
    {
        var assets = Assets(
            direct: [],
            packages: new() { ["Microsoft.EntityFrameworkCore.Relational"] = ["Microsoft.EntityFrameworkCore"], ["Microsoft.EntityFrameworkCore"] = [] },
            projects: new() { ["Bellhop.EntityFrameworkCore"] = ["Microsoft.EntityFrameworkCore.Relational"] });

        DependencyAudit.DataAccessViolations(packageId, Read(assets)).Should().HaveCount(2)
            .And.AllSatisfy(v => v.Should().Contain("only Bellhop.EntityFrameworkCore references Entity Framework Core"));
    }

    [Fact]
    [Trait("Req", "TECH-36")]
    public void PlainAdoNetProvider_Passes()
    {
        var assets = Assets(
            direct: ["Npgsql", "Microsoft.Extensions.Logging.Abstractions"],
            packages: new() { ["Npgsql"] = ["Microsoft.Extensions.Logging.Abstractions"], ["Microsoft.Extensions.Logging.Abstractions"] = [] });

        DependencyAudit.DataAccessViolations("Bellhop.PostgreSql", Read(assets)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-89")]
    [InlineData("Microsoft.AspNetCore.SignalR")]
    [InlineData("Microsoft.AspNetCore.SignalR.Client")]
    [InlineData("Microsoft.AspNetCore.SignalR.Protocols.MessagePack")]
    [InlineData("Microsoft.Azure.SignalR")]
    public void SignalRInTheDashboard_Fails(string id)
    {
        var assets = Assets(direct: [id], packages: new() { [id] = [] });

        DependencyAudit.SignalRViolations("Bellhop.Dashboard", Read(assets)).Should().ContainSingle().Which.Should().StartWith("TECH-89").And.Contain(id);
    }

    [Fact]
    [Trait("Req", "TECH-89")]
    public void SignalRReachedTransitively_Fails()
    {
        var assets = Assets(
            direct: ["Some.Realtime"],
            packages: new() { ["Some.Realtime"] = ["Microsoft.AspNetCore.SignalR.Common"], ["Microsoft.AspNetCore.SignalR.Common"] = [] });

        DependencyAudit.SignalRViolations("Bellhop.Dashboard", Read(assets)).Should().ContainSingle().Which.Should().Contain("Microsoft.AspNetCore.SignalR.Common");
    }

    [Fact]
    [Trait("Req", "TECH-89")]
    public void NoSignalRPackage_Passes()
    {
        var assets = Assets(direct: ["Microsoft.Extensions.Options"], packages: new() { ["Microsoft.Extensions.Options"] = [] });

        DependencyAudit.SignalRViolations("Bellhop.Dashboard", Read(assets)).Should().BeEmpty();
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

        DependencyAudit.RedisClientViolations(DependencyAudit.RedisPackage, Read(assets)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-52")]
    [InlineData("3.4.19")]
    [InlineData("3.4.20-preview.1")]
    [InlineData("2.8.58")]
    public void StackExchangeRedisBelow3_4_20_InTheRedisStore_Fails(string version)
    {
        var assets = WithVersion(Assets(direct: ["StackExchange.Redis"], packages: new() { ["StackExchange.Redis"] = [] }), "StackExchange.Redis", version);

        DependencyAudit.RedisClientViolations(DependencyAudit.RedisPackage, Read(assets)).Should().ContainSingle()
            .Which.Should().Be($"TECH-52: Bellhop.Redis resolves StackExchange.Redis {version}, below 3.4.20.");
    }

    [Fact]
    [Trait("Req", "TECH-52")]
    public void RedisStoreWithoutStackExchangeRedis_Fails()
    {
        var assets = Assets(direct: ["Microsoft.Extensions.Logging.Abstractions"], packages: new() { ["Microsoft.Extensions.Logging.Abstractions"] = [] });

        DependencyAudit.RedisClientViolations(DependencyAudit.RedisPackage, Read(assets)).Should().ContainSingle()
            .Which.Should().Contain("does not depend on StackExchange.Redis");
    }

    [Theory]
    [Trait("Req", "TECH-52")]
    [InlineData("NRedisStack")]
    [InlineData("ServiceStack.Redis")]
    [InlineData("CSRedisCore")]
    [InlineData("FreeRedis")]
    [InlineData("Valkey.Glide")]
    [InlineData("BeetleX.Redis")]
    [InlineData("Microsoft.Extensions.Caching.StackExchangeRedis")]
    public void AnotherRedisClientInTheRedisStore_DirectOrTransitive_Fails(string id)
    {
        var direct = Assets(direct: ["StackExchange.Redis", id], packages: new() { ["StackExchange.Redis"] = [], [id] = [] });
        var transitive = Assets(
            direct: ["StackExchange.Redis", "Some.Library"],
            packages: new() { ["StackExchange.Redis"] = [], ["Some.Library"] = [id], [id] = [] });

        foreach (var assets in new[] { direct, transitive })
        {
            DependencyAudit.RedisClientViolations(DependencyAudit.RedisPackage, Read(WithVersion(assets, "StackExchange.Redis", "3.4.35")))
                .Should().ContainSingle().Which.Should().Be($"TECH-52: Bellhop.Redis depends on the Redis client {id} 1.0.0; it reaches the server through StackExchange.Redis alone.");
        }
    }

    [Theory]
    [Trait("Req", "TECH-52")]
    [InlineData("Bellhop")]
    [InlineData("Bellhop.PostgreSql")]
    [InlineData("Bellhop.Dashboard")]
    public void RedisClientInAnyOtherPackage_Fails_NamingTheOnePackageThatTalksToRedis(string packageId)
    {
        var assets = Assets(direct: ["Some.Cache"], packages: new() { ["Some.Cache"] = ["StackExchange.Redis"], ["StackExchange.Redis"] = [] });

        DependencyAudit.RedisClientViolations(packageId, Read(assets)).Should().ContainSingle()
            .Which.Should().Be($"TECH-52: {packageId} depends on the Redis client StackExchange.Redis 1.0.0; only Bellhop.Redis talks to Redis.");
    }

    [Fact]
    [Trait("Req", "TECH-52")]
    public void RedisStorePackageItself_IsNoRedisClient()
    {
        var assets = Assets(direct: ["Bellhop.Redis"], packages: new() { ["Bellhop.Redis"] = [] });

        DependencyAudit.RedisClientViolations("Bellhop.Redis.Extras", Read(assets)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-52")]
    public void PackageWithoutARedisClient_Passes()
    {
        var assets = Assets(direct: ["Npgsql"], packages: new() { ["Npgsql"] = ["System.IO.Hashing"], ["System.IO.Hashing"] = [] });

        DependencyAudit.RedisClientViolations("Bellhop.PostgreSql", Read(assets)).Should().BeEmpty();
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
        DependencyAudit.ReadRuntimeDependencies(assets, (_, _) => Microsoft);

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

using Bellhop.Hosting;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// A node on Garnet: without --lua the host's start fails naming --lua, before anything is written; with it the check
/// passes, and without an append-only file the warning names --aof-commit-wait. Garnet has no MONITOR, so what the store
/// wrote is read with SCAN.
/// </summary>
public sealed class GarnetDetectionTests(GarnetServers garnet) : IClassFixture<GarnetServers>
{
    [Fact]
    [Trait("Req", "SCN-501")]
    [Trait("Req", "REQ-502")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "NFR-41")]
    public async Task GarnetWithoutLua_FailsTheHostsStart_NamingLua_WithNothingWrittenAndNoSecret()
    {
        var prefix = $"bt-{Guid.NewGuid():N}:";
        await using var host = RedisHost.Create(b => b.UseRedis(garnet.WithoutScripting.ConnectionString, o => o.KeyPrefix = prefix).AddWorker());

        var failure = await host.TryStartAsync();

        failure.Should().NotBeNull("a server without scripting fails the start");
        var refusal = Chain(failure!).OfType<StoreServerRefusedException>().Should().ContainSingle().Subject;
        refusal.Message.Should().Contain("--lua").And.Contain("Garnet");
        host.Host.Node().State.Should().Be(NodeState.StartupFailed, "the node never reached Running");
        host.Logged("NodeRunning").Should().BeEmpty();
        host.Logged("SchemaMigrated").Should().BeEmpty("the connection checks come before the migration");
        host.Logged("NodeStartFailed").Should().ContainSingle();
        (await garnet.WithoutScripting.KeysAsync()).Should().BeEmpty("no Bellhop key was written to the server");
        ((RedisJobStore)host.Store).Readiness.State.Should().Be(RedisStoreState.Connecting, "the store never became ready");
        host.Logs.Entries.Should().NotContain(e => SecretScan.Find(e.Message).Count > 0 || (e.Exception != null && SecretScan.Find(e.Exception.ToString()).Count > 0));
    }

    [Fact]
    [Trait("Req", "REQ-502")]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "REQ-503")]
    [Trait("Req", "NFR-41")]
    public async Task GarnetWithLua_PassesTheCheck_AndWarnsWithoutAnAppendOnlyFile_NamingAofCommitWait()
    {
        var prefix = $"bt-{Guid.NewGuid():N}:";
        await using var host = RedisHost.Create(b => b.UseRedis(garnet.WithScripting.ConnectionString, o => o.KeyPrefix = prefix).AddClient());

        var failure = await host.TryStartAsync();

        failure.Should().BeNull("Garnet with --lua runs the trivial script");
        host.Host.Node().State.Should().Be(NodeState.Running);
        var store = (RedisJobStore)host.Store;
        store.Readiness.Server!.Family!.Name.Should().Be("Garnet");
        host.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain("Store: RedisJobStore on Garnet ");
        var warning = host.Logged("PersistenceWithoutAof").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level).Should().Be((4308, LogLevel.Warning));
        warning.Message.Should().Contain("--aof-commit-wait").And.Contain("acknowledged jobs can be lost in a crash");
        host.Logged("EvictionPolicyUnknown").Should().ContainSingle("Garnet reports no maxmemory-policy, and the store does not refuse a policy it cannot read");
        host.Logged("ServerFamilyNotRecognised").Should().BeEmpty();
        host.Logs.Entries.Should().NotContain(e => SecretScan.Find(e.Message).Count > 0);
    }

    [Fact]
    [Trait("Req", "REQ-503")]
    public async Task GarnetWithAnAppendOnlyFile_LogsNoPersistenceWarning()
    {
        var prefix = $"bt-{Guid.NewGuid():N}:";
        await using var host = RedisHost.Create(b => b.UseRedis(garnet.WithAof.ConnectionString, o => o.KeyPrefix = prefix).AddClient());

        await host.StartAsync();

        ((RedisJobStore)host.Store).Readiness.Server!.Aof.Should().BeTrue("CONFIG GET appendonly answers yes, as INFO has no aof_enabled");
        host.Logged("PersistenceWithoutAof").Should().BeEmpty();
        host.Logged("PersistenceUnknown").Should().BeEmpty();
        host.Logged("ServerDetected").Should().ContainSingle();
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}

using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// The warnings of a run whose record a reset erased name the store's namespace under "Namespace", the name every other
/// Redis event gives it, which log consumers and alerts filter on.
/// </summary>
public sealed class RunOutcomeWarningTests(RedisServer server) : RedisTest(server), IDisposable
{
    private readonly CapturingLoggerProvider _logs = new();

    [Fact]
    [Trait("Req", "REQ-521")]
    public async Task TheMinimalOutcomesWarning_NamesTheNamespace_AsNamespace()
    {
        using var factory = LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));
        var store = Scope.CreateStore(loggerFactory: factory);
        store.WorkerStarting();
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "mail"), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, "node-1", TimeSpan.FromMinutes(5), Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();

        (await store.EndRunAsync(job, token, "node-1", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

        var logged = _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "RunOutcomeRecreated").Which;
        logged.Value("Namespace").Should().Be(StoreNamespace.Default);
    }

    [Fact]
    [Trait("Req", "REQ-534")]
    public async Task TheDuplicateCancelledWarning_NamesTheNamespace_AsNamespace()
    {
        using var factory = LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));
        var store = Scope.CreateStore(loggerFactory: factory);
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "mail", uniqueKey: "invoice-7"), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(job, "node-1", TimeSpan.FromMinutes(5), Ct)).Claimed!.LeaseToken;
        await Scope.FlushAsync();
        (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "mail", uniqueKey: "invoice-7"), "client", Ct)).Outcome.Should().Be(JobCreationOutcome.Created);

        (await store.RenewLeaseAsync(job, token, TimeSpan.FromMinutes(5), Ct)).Should().NotBeNull();

        var logged = _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "DuplicateCancelledAfterReset").Which;
        logged.Value("Namespace").Should().Be(StoreNamespace.Default);
    }

    public void Dispose() => _logs.Dispose();
}

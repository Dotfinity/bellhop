using System.Reflection;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Redis.Tests;

/// <summary>
/// The Redis store is reached through IJobStore alone, with IJobIndex, reports a fixed capability set, and refuses every
/// member it does not support yet by name, before it sends anything: the job lifecycle is supported, and what later
/// changes add is refused; its store here points at a port where no server
/// listens, so a member that tried to connect would fail with a connection error instead.
/// </summary>
public sealed class RedisStoreContractTests
{
    private const string Unreachable = "127.0.0.1:1,connectTimeout=500,password=" + SecretScan.CanaryPassword;

    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
    {
        nameof(IJobStore.GetUtcNowAsync),
        nameof(IJobStore.GetSchemaAsync),
        nameof(IJobStore.MigrateAsync),
        nameof(IJobStore.GetCapabilitiesAsync),
        nameof(IJobStore.CreateJobInTransactionAsync),
        nameof(IJobStore.CreateJobAsync),
        nameof(IJobStore.CreateJobsAsync),
        nameof(IJobStore.GetJobAsync),
        nameof(IJobStore.GetJobHistoryAsync),
        nameof(IJobStore.PromoteDueJobsAsync),
        nameof(IJobStore.ClaimJobAsync),
        nameof(IJobStore.ClaimJobByIdAsync),
        nameof(IJobStore.RenewLeaseAsync),
        nameof(IJobStore.MarkJobSucceededAsync),
        nameof(IJobStore.MarkJobSucceededWithResultAsync),
        nameof(IJobStore.GetJobResultAsync),
        nameof(IJobStore.MarkJobFailedAsync),
        nameof(IJobStore.CancelJobAsync),
        nameof(IJobStore.GetCancellationRequestsAsync),
        nameof(IJobStore.MarkJobCancelledAsync),
        nameof(IJobStore.ReleaseJobAsync),
        nameof(IJobStore.RecordDetachmentAsync),
        nameof(IJobStore.RequeueJobAsync),
        nameof(IJobStore.DeleteJobAsync),
        nameof(IJobStore.RecoverExpiredLeasesAsync),
        nameof(IJobStore.SetQueuePausedAsync),
        nameof(IJobStore.SetQueueConcurrencyLimitAsync),
        nameof(IJobStore.SetMaintenanceAsync),
        nameof(IJobStore.GetProcessingControlsAsync),
        nameof(IJobStore.SetConcurrencyKeyMaxAsync),
        nameof(IJobStore.SetRateLimitAsync),
        nameof(IJobStore.GetThrottlesAsync),
        nameof(IJobStore.RecordHeartbeatAsync),
        nameof(IJobStore.RecordNodeStoppedAsync),
        nameof(IJobStore.GetNodesAsync),
        nameof(IJobStore.ReturnUnroutableJobsAsync),
        nameof(IJobStore.MarkUnroutableJobsAsync),
        nameof(IJobStore.WaitForWorkAsync),
        nameof(IJobStore.AppendJobLogAsync),
        nameof(IJobStore.GetJobLogAsync),
        nameof(IJobStore.SetJobProgressAsync),
        nameof(IJobStore.AddJobTagAsync),
        nameof(IJobIndex.AddAsync),
        nameof(IJobIndex.RemoveAsync),
        nameof(IJobIndex.QueryAsync),
        nameof(IJobIndex.CountAsync),
        nameof(IJobStore.QueryJobsAsync),
        nameof(IJobStore.QueryDeadLetteredJobsAsync),
        nameof(IJobStore.GetJobCountsAsync),
        nameof(IJobStore.GetQueueDepthsAsync),
        nameof(IJobStore.GetSchedulingLagAsync),
        nameof(IJobStore.CreateContinuationAsync),
        nameof(IJobStore.CreateChainAsync),
        nameof(IJobStore.CreateBatchAsync),
        nameof(IJobStore.GetBatchAsync),
        nameof(IJobStore.RemoveExpiredJobsAsync),
        nameof(IJobStore.RemoveExpiredBatchesAsync),
        nameof(IJobStore.GetRecurringJobsAsync),
        nameof(IJobStore.AddRecurringJobAsync),
        nameof(IJobStore.CreateOccurrenceAsync),
        nameof(IJobStore.StartWaitingOccurrencesAsync),
        nameof(IJobStore.GetOccurrencesAsync),
        nameof(IJobStore.GetLastOutcomeAsync),
        nameof(IJobStore.GetDueRecurringJobsAsync),
        nameof(IJobStore.WriteRecurringJobAsync),
        nameof(IJobStore.GetRecurringMissesAsync),
        nameof(IJobStore.RemoveExpiredRecurringMissesAsync),
        nameof(IJobStore.TakeNotificationLeaseAsync),
        nameof(IJobStore.RenewNotificationLeaseAsync),
        nameof(IJobStore.ReleaseNotificationLeaseAsync),
        nameof(IJobStore.GetNotificationLeaseAsync),
        nameof(IJobStore.PublishNotificationRulesAsync),
        nameof(IJobStore.GetNotificationRulesAsync),
        nameof(IJobStore.CreateNotificationDeliveryAsync),
        nameof(IJobStore.UpdateNotificationDeliveryAsync),
        nameof(IJobStore.GetNotificationDeliveriesAsync),
        nameof(IJobStore.GetDueNotificationDeliveriesAsync),
        nameof(IJobStore.RequestNotificationTestAsync),
        nameof(IJobStore.GetLatestNotificationDeliveriesAsync),
        nameof(IJobStore.CreateRuleNotificationDeliveryAsync),
        nameof(IJobStore.CreateNotificationDigestsAsync),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> UnsupportedMembers => new(
        StoreMethods().Select(m => m.Name).Where(n => !Supported.Contains(n)).Distinct());

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-70")]
    public void RedisStore_IsReachedThroughTheStoreContractAlone()
    {
        var store = typeof(RedisJobStore);
        store.GetInterfaces().Should().BeEquivalentTo([typeof(IJobStore), typeof(IJobIndex), typeof(IAsyncDisposable), typeof(IDisposable)]);

        var implemented = store.GetInterfaces().SelectMany(i => store.GetInterfaceMap(i).TargetMethods).ToHashSet();
        store.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => !implemented.Contains(m))
            .Select(m => m.Name)
            .Should().BeEmpty("everything the store offers is part of the contract");
        store.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).Should().BeEmpty();
        store.IsPublic.Should().BeFalse("applications reach the store through UseRedis and IJobStore");
    }

    [Fact]
    [Trait("Req", "TECH-52")]
    [Trait("Req", "TECH-70")]
    public void RedisAssembly_ReachesTheServerThroughStackExchangeRedisAlone()
    {
        var references = typeof(RedisJobStore).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        references.Should().Contain("StackExchange.Redis");
        references.Where(n => n.Contains("Redis", StringComparison.OrdinalIgnoreCase) || n.Contains("Valkey", StringComparison.OrdinalIgnoreCase))
            .Should().Equal("StackExchange.Redis");
    }

    [Theory]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-70")]
    [MemberData(nameof(UnsupportedMembers))]
    public async Task MemberNotSupportedYet_ThrowsNotSupported_NamingTheMember_BeforeAnyIo(string member)
    {
        await using var store = UnreachableStore();

        foreach (var method in StoreMethods().Where(m => m.Name == member))
        {
            var failure = await CallAsync(store, method);

            failure.Should().BeOfType<NotSupportedException>($"{method} does no I/O before it refuses");
            failure!.Message.Should().Be(
                $"The Redis store (Bellhop.Redis) does not support {member} yet: this preview runs jobs through their lifecycle, " +
                $"but not what {member} does. Use another store, such as Bellhop.PostgreSql, where that is needed.");
        }
    }

    [Fact]
    [Trait("Req", "REQ-512")]
    [Trait("Req", "TECH-33")]
    [Trait("Req", "REQ-153")]
    public async Task CreatingAJobInATransaction_IsRefused_NamingTransactionalEnqueueAndTheStore_BeforeAnyIo()
    {
        await using var store = UnreachableStore();
        await using var transaction = new ForeignTransaction();

        var refusal = await FluentActions.Awaiting(() => store.CreateJobInTransactionAsync(new NewJob("PlainJob", "{}", "default"), transaction, "client", Ct))
            .Should().ThrowAsync<NotSupportedException>();

        refusal.Which.Message.Should().StartWith("The store Bellhop.Redis.RedisJobStore does not support transactional enqueue (StoreCapabilities.TransactionalEnqueue)")
            .And.Contain("nothing was stored");
    }

    [Theory]
    [Trait("Req", "REQ-512")]
    [Trait("Req", "TECH-33")]
    [InlineData("bellhop:", "default")]
    [InlineData("orders:", "billing")]
    [InlineData("x", "tenant_9")]
    public async Task Capabilities_ArePushNotificationsResultStorageAndNamespaces_WithoutTransactionalEnqueue_WhateverTheOptions(string prefix, string namespaceName)
    {
        await using var store = new RedisJobStore(
            new RedisConnection(Unreachable), new RedisStoreOptions { KeyPrefix = prefix }, new FakeTimeProvider(), NullLoggerFactory.Instance, namespaceName);

        var capabilities = await store.GetCapabilitiesAsync(Ct);

        capabilities.Should().Be(StoreCapabilities.PushNotifications | StoreCapabilities.ResultStorage | StoreCapabilities.Namespaces);
        capabilities.HasFlag(StoreCapabilities.TransactionalEnqueue).Should().BeFalse("no Redis server joins the application's SQL transaction");
        typeof(RedisStoreOptions).GetProperties().Select(p => p.Name).Should().Equal(
            [nameof(RedisStoreOptions.KeyPrefix), nameof(RedisStoreOptions.StaleNodeAge)], "no option touches the capabilities");
    }

    [Theory]
    [Trait("Req", "TECH-33")]
    [Trait("Req", "TECH-70")]
    [InlineData(nameof(IJobStore.GetCapabilitiesAsync))]
    [InlineData(nameof(IJobStore.GetUtcNowAsync))]
    [InlineData(nameof(IJobStore.GetSchemaAsync))]
    [InlineData(nameof(IJobStore.MigrateAsync))]
    [InlineData(nameof(IJobStore.WaitForWorkAsync))]
    public async Task SupportedMember_WithACancelledToken_ThrowsOperationCanceled_BeforeAnyIo(string member)
    {
        await using var store = UnreachableStore();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var method = typeof(IJobStore).GetMethod(member)!;

        var failure = await CallAsync(store, method, cancelled.Token);

        failure.Should().BeAssignableTo<OperationCanceledException>();
    }

    private static RedisJobStore UnreachableStore() =>
        new(new RedisConnection(Unreachable), new RedisStoreOptions(), new FakeTimeProvider(), NullLoggerFactory.Instance);

    private static IEnumerable<MethodInfo> StoreMethods() =>
        typeof(IJobStore).GetMethods().Concat(typeof(IJobStore).GetInterfaces().SelectMany(i => i.GetMethods()));

    /// <summary>Calls the member with default arguments; returns what it threw, synchronously or through its task.</summary>
    private static async Task<Exception?> CallAsync(IJobStore store, MethodInfo method, CancellationToken? ct = null)
    {
        var arguments = method.GetParameters()
            .Select(p => p.ParameterType == typeof(CancellationToken) ? ct ?? Ct
                : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
            .ToArray();
        try
        {
            var result = method.Invoke(store, arguments);
            if (result is Task task)
            {
                await task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            }
        }
        catch (TargetInvocationException exception)
        {
            return exception.InnerException;
        }
        catch (Exception exception)
        {
            return exception;
        }

        return null;
    }
}

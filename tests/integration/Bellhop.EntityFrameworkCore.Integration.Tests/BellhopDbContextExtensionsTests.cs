using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.EntityFrameworkCore.Tests;

/// <summary>
/// dbContext.EnqueueAsync on a DbContext registered beside Bellhop, with the PostgreSQL store on the application's
/// database: the job is written in the context's current transaction, so it exists, and a worker runs it, exactly when
/// the entities saved in that transaction do.
/// </summary>
public sealed class BellhopDbContextExtensionsTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-431")]
    [Trait("Req", "TECH-49")]
    [Trait("Req", "INV-101")]
    public async Task AnEntityAndAJobSavedInTheContextsTransaction_AreUnclaimedWhileItIsOpen_AndBothStoredAndTheJobRun_OnceItCommits()
    {
        await using var nodes = await ShopNodes.StartAsync(server, workers: 1);
        await using var scope = nodes.Scope(out var context);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        context.Orders.Add(new Order { Id = 1, Customer = "ada" });
        await context.SaveChangesAsync(Ct);

        var result = await context.EnqueueAsync(new ShipOrder(1), ct: Ct);
        await nodes.RunClaimPassesAsync();

        result.WasDuplicate.Should().BeFalse();
        nodes.Shipped.Orders.Should().BeEmpty("no worker claims the job while the context's transaction is open");
        (await nodes.Reader.GetJobAsync(result.JobId, Ct)).Should().BeNull();
        (await nodes.OrdersAsync()).Should().BeEmpty();

        await transaction.CommitAsync(Ct);
        await nodes.RunUntilSucceededAsync(result.JobId);

        nodes.Shipped.Orders.Should().Equal(1);
        (await nodes.OrdersAsync()).Should().Equal(1);
    }

    [Theory]
    [InlineData("factory")]
    [InlineData("pooled factory")]
    [Trait("Req", "REQ-431")]
    [Trait("Req", "TECH-49")]
    public async Task AContextFromTheApplicationsDbContextFactory_EnqueuesInItsTransaction_AndTheJobRunsOnceItCommits(string registration)
    {
        await using var nodes = await ShopNodes.StartAsync(server, workers: 1, registration: registration);
        var factory = nodes.App.Services.GetRequiredService<IDbContextFactory<ShopContext>>();
        await using var context = await factory.CreateDbContextAsync(Ct);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        context.Orders.Add(new Order { Id = 1, Customer = "ada" });
        await context.SaveChangesAsync(Ct);

        var id = (await context.EnqueueAsync(new ShipOrder(1), ct: Ct)).JobId;
        (await nodes.Reader.GetJobAsync(id, Ct)).Should().BeNull("the transaction is still open");
        await transaction.CommitAsync(Ct);
        await nodes.RunUntilSucceededAsync(id);

        nodes.Shipped.Orders.Should().Equal(1);
        (await nodes.OrdersAsync()).Should().Equal(1);
    }

    [Fact]
    [Trait("Req", "REQ-431")]
    [Trait("Req", "TECH-49")]
    [Trait("Req", "SCN-113")]
    public async Task WhenTheContextsTransactionRollsBack_NeitherTheEntityNorTheJobIsStored_AndNoWorkerRunsIt()
    {
        await using var nodes = await ShopNodes.StartAsync(server, workers: 1);
        JobId rolledBack;
        await using (var scope = nodes.Scope(out var context))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            context.Orders.Add(new Order { Id = 1, Customer = "ada" });
            await context.SaveChangesAsync(Ct);
            rolledBack = (await context.EnqueueAsync(new ShipOrder(1), ct: Ct)).JobId;
            await transaction.RollbackAsync(Ct);
        }

        await nodes.RunClaimPassesAsync();
        await SaveAndEnqueueAsync(nodes, 2, commit: true);
        await nodes.RunUntilShippedAsync(1);

        nodes.Shipped.Orders.Should().Equal([2], "the worker runs the job committed after, and never the rolled-back one");
        (await nodes.Reader.GetJobAsync(rolledBack, Ct)).Should().BeNull();
        (await nodes.OrdersAsync()).Should().Equal(2);
        (await nodes.JobCountAsync()).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-431")]
    [Trait("Req", "TECH-49")]
    [Trait("Req", "INV-101")]
    public async Task WithTwoWorkersClaiming_OverRandomCommitsAndRollbacks_AJobExistsAndRunsExactlyWhenItsEntityWasStored()
    {
        const int Transactions = 80;
        const int Lanes = 4;
        var random = new Random(431);
        var commits = Enumerable.Range(0, Transactions).Select(_ => random.Chance()).ToArray();
        await using var nodes = await ShopNodes.StartAsync(server, workers: 2);
        var jobs = new ConcurrentDictionary<int, JobId>();

        await Task.WhenAll(Enumerable.Range(0, Lanes).Select(lane => Task.Run(
            async () =>
            {
                for (var order = lane; order < Transactions; order += Lanes)
                {
                    jobs[order] = await SaveAndEnqueueAsync(nodes, order, commits[order]);
                }
            },
            Ct)));
        var committed = Enumerable.Range(0, Transactions).Where(i => commits[i]).ToList();
        await nodes.RunUntilShippedAsync(committed.Count);
        await nodes.RunClaimPassesAsync();

        committed.Should().NotBeEmpty().And.HaveCountLessThan(Transactions, "the seed rolls some transactions back");
        (await nodes.OrdersAsync()).Should().Equal(committed);
        nodes.Shipped.Orders.Should().BeEquivalentTo(committed, "every committed order's job ran, once, and no other did");
        for (var order = 0; order < Transactions; order++)
        {
            (await nodes.Reader.GetJobAsync(jobs[order], Ct) is not null).Should().Be(commits[order], "order {0}'s job exists exactly when the order does", order);
        }
    }

    [Fact]
    [Trait("Req", "REQ-431")]
    [Trait("Req", "TECH-49")]
    public async Task AContextWithNoCurrentTransaction_IsRejected_AndNothingIsStored()
    {
        await using var nodes = await ShopNodes.StartAsync(server, workers: 0);
        await using var scope = nodes.Scope(out var context);

        await FluentActions.Awaiting(() => context.EnqueueAsync(new ShipOrder(1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The ShopContext has no current transaction, so the job was not enqueued. Begin one with context.Database.BeginTransactionAsync()*");

        (await nodes.JobCountAsync()).Should().Be(0);
        nodes.AppLogs.Entries.Should().NotContain(e => e.EventId.Name == "JobCreationFailed");
    }

    [Fact]
    [Trait("Req", "REQ-431")]
    [Trait("Req", "TECH-49")]
    public async Task OptionsThatSetATransaction_AreRejected_NothingIsStored_AndTheContextsTransactionStaysUsable()
    {
        await using var nodes = await ShopNodes.StartAsync(server, workers: 0);
        await using var scope = nodes.Scope(out var context);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        await using var other = await nodes.Db.OpenAsync();
        await using var otherTransaction = await other.BeginTransactionAsync(Ct);

        var refused = await FluentActions.Awaiting(() => context.EnqueueAsync(new ShipOrder(1), new EnqueueOptions { Transaction = otherTransaction }, Ct))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("EnqueueOptions.Transaction is set, but this call creates the job in the context's current transaction*");

        refused.Which.ParamName.Should().Be("options");
        await otherTransaction.CommitAsync(Ct);
        context.Orders.Add(new Order { Id = 1, Customer = "ada" });
        await context.SaveChangesAsync(Ct);
        await transaction.CommitAsync(Ct);
        (await nodes.OrdersAsync()).Should().Equal(1);
        (await nodes.JobCountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "REQ-431")]
    [Trait("Req", "TECH-49")]
    public async Task AContextNotCreatedFromTheApplicationsContainer_IsRejected_NamingTheRegistration_AndNothingIsStored(bool containerWithoutBellhop)
    {
        await using var nodes = await ShopNodes.StartAsync(server, workers: 0);
        await using var container = new ServiceCollection()
            .AddDbContext<ShopContext>(o => o.UseNpgsql(nodes.Db.ConnectionString))
            .BuildServiceProvider();
        await using var scope = container.CreateAsyncScope();
        await using var context = containerWithoutBellhop
            ? scope.ServiceProvider.GetRequiredService<ShopContext>()
            : new ShopContext(new DbContextOptionsBuilder<ShopContext>().UseNpgsql(nodes.Db.ConnectionString).Options);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);

        await FluentActions.Awaiting(() => context.EnqueueAsync(new ShipOrder(1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The ShopContext was not created from a container where Bellhop's IJobClient is registered*AddDbContext*AddBellhop*");

        await transaction.RollbackAsync(Ct);
        (await nodes.JobCountAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-431")]
    [Trait("Req", "TECH-49")]
    [Trait("Req", "INV-101")]
    public async Task AContextOnAnotherDatabaseThanTheStores_IsRefusedByTheStore_NothingIsStored_AndItsTransactionStaysUsable()
    {
        await using var elsewhere = await server.CreateDatabaseAsync();
        await ShopNodes.CreateOrdersTableAsync(elsewhere.ConnectionString);
        await using var nodes = await ShopNodes.StartAsync(server, workers: 0, contextConnectionString: elsewhere.ConnectionString);
        await using var scope = nodes.Scope(out var context);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        context.Orders.Add(new Order { Id = 1, Customer = "ada" });
        await context.SaveChangesAsync(Ct);

        await FluentActions.Awaiting(() => context.EnqueueAsync(new ShipOrder(1), ct: Ct))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The transaction is on a connection to a different database than the PostgreSQL store's*nothing was written*");

        await transaction.CommitAsync(Ct);
        (await elsewhere.ScalarAsync<long>("SELECT count(*) FROM \"Orders\"")).Should().Be(1, "the refusal leaves the context's transaction usable");
        (await nodes.JobCountAsync()).Should().Be(0);
        nodes.AppLogs.Entries.Should().NotContain(e => e.EventId.Name == "JobCreationFailed", "the store refused the call before writing");
    }

    [Fact]
    [Trait("Req", "REQ-431")]
    [Trait("Req", "TECH-49")]
    [Trait("Req", "REQ-153")]
    public async Task OnTheInMemoryStore_TheCallIsRejected_NamingTheCapabilityAndTheStore_AndNothingIsStored()
    {
        await using var nodes = await ShopNodes.StartAsync(server, workers: 0, store: bellhop => bellhop.UseInMemoryStore());
        await using var scope = nodes.Scope(out var context);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);

        await FluentActions.Awaiting(() => context.EnqueueAsync(new ShipOrder(1), ct: Ct))
            .Should().ThrowAsync<NotSupportedException>()
            .WithMessage("The store Bellhop.Storage.InMemoryJobStore does not support transactional enqueue (StoreCapabilities.TransactionalEnqueue)*nothing was stored*");

        ((InMemoryJobStore)nodes.App.Services.GetRequiredService<IJobStore>()).ListJobs().Should().BeEmpty();
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    [Trait("Req", "REQ-431")]
    [Trait("Req", "TECH-49")]
    public async Task ASecondJobWithTheKeyInTheSameTransaction_IsADuplicateOfTheFirst()
    {
        await using var nodes = await ShopNodes.StartAsync(server, workers: 0);
        await using var scope = nodes.Scope(out var context);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        var keyed = new EnqueueOptions { UniqueKey = "ship-1" };

        var first = await context.EnqueueAsync(new ShipOrder(1), keyed, Ct);
        var second = await context.EnqueueAsync(new ShipOrder(1), keyed, Ct);
        await transaction.CommitAsync(Ct);

        (first.WasDuplicate, second).Should().Be((false, new EnqueueResult(first.JobId, WasDuplicate: true)));
        (await nodes.JobCountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("null context")]
    [InlineData("null job")]
    [InlineData("cancelled")]
    [Trait("Req", "TECH-49")]
    public async Task InvalidArguments_AreRejected_AndNothingIsStored(string fault)
    {
        await using var nodes = await ShopNodes.StartAsync(server, workers: 0);
        await using var scope = nodes.Scope(out var context);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var call = () => (fault == "null context" ? null! : context).EnqueueAsync(
            fault == "null job" ? null! : new ShipOrder(1), ct: fault == "cancelled" ? cancelled.Token : Ct);

        if (fault == "cancelled")
        {
            await call.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            (await call.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be(fault == "null job" ? "job" : "context");
        }

        await transaction.CommitAsync(Ct);
        (await nodes.JobCountAsync()).Should().Be(0);
    }

    private static async Task<JobId> SaveAndEnqueueAsync(ShopNodes nodes, int order, bool commit)
    {
        await using var scope = nodes.Scope(out var context);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        context.Orders.Add(new Order { Id = order, Customer = $"customer-{order}" });
        await context.SaveChangesAsync(Ct);
        var id = (await context.EnqueueAsync(new ShipOrder(order), ct: Ct)).JobId;
        if (commit)
        {
            await transaction.CommitAsync(Ct);
        }
        else
        {
            await transaction.RollbackAsync(Ct);
        }

        return id;
    }
}

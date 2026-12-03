using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Bellhop.Samples.TransactionalEnqueue;

/// <summary>The application's DbContext, on the same PostgreSQL database as Bellhop's store.</summary>
public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options)
{
    /// <summary>The orders.</summary>
    public DbSet<Order> Orders => Set<Order>();

    /// <summary>Creates the orders table unless the database already has it. A real application applies migrations.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task that completes when the table exists.</returns>
    public async Task CreateOrdersTableAsync(CancellationToken ct)
    {
        // Not EnsureCreatedAsync: it creates nothing in a database that has any table already, as one with Bellhop's
        // schema has. So check for this table alone, and create the model's tables when it is missing.
        var exists = await Database
            .SqlQuery<bool>($"SELECT to_regclass('orders') IS NOT NULL AS \"Value\"")
            .SingleAsync(ct);
        if (!exists)
        {
            await this.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(ct);
        }
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Order>(order =>
        {
            order.ToTable("orders");
            order.Property(o => o.Customer).HasMaxLength(Order.MaxCustomerLength);
        });
}

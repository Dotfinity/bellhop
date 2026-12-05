using Microsoft.EntityFrameworkCore;

namespace Bellhop.EntityFrameworkCore.Tests;

/// <summary>An application's DbContext, on PostgreSQL.</summary>
public sealed class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Order>().Property(o => o.Id).ValueGeneratedNever();
}

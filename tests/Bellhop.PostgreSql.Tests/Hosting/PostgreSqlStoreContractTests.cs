using System.Reflection;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Hosting;

public sealed class PostgreSqlStoreContractTests
{
    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-48")]
    public void PostgreSqlStore_IsReachedThroughTheStoreContractAlone()
    {
        var store = typeof(PostgreSqlJobStore);
        store.GetInterfaces().Should().BeEquivalentTo([typeof(IJobStore), typeof(IJobIndex), typeof(IAsyncDisposable), typeof(IDisposable)]);

        var implemented = store.GetInterfaces()
            .SelectMany(i => store.GetInterfaceMap(i).TargetMethods)
            .ToHashSet();
        store.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => !implemented.Contains(m))
            .Select(m => m.Name)
            .Should().BeEmpty("everything the store offers is part of the contract");
        store.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-36")]
    public void PostgreSqlAssembly_ReferencesNoOrmAssembly()
    {
        var references = typeof(PostgreSqlJobStore).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();

        references.Should().Contain("Npgsql");
        references.Should().NotContain(n => n != null && (n.Contains("EntityFrameworkCore", StringComparison.Ordinal) || n.StartsWith("Dapper", StringComparison.Ordinal)));
    }
}

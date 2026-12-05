using System.Reflection;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

public sealed class JobStoreContractTests
{
    private static readonly Type[] _asyncReturnTypes =
    [
        typeof(Task), typeof(Task<>), typeof(ValueTask), typeof(ValueTask<>), typeof(IAsyncEnumerable<>),
    ];

    [Fact]
    [Trait("Req", "TECH-31")]
    public void EveryStoreMethod_IsAsynchronous() =>
        NotAsynchronous(typeof(IJobStore)).Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-31")]
    public void AsynchronyCheck_FailsForASynchronousMethod() =>
        NotAsynchronous(typeof(IStoreWithASynchronousMethod)).Should().Equal(nameof(IStoreWithASynchronousMethod.Count));

    [Fact]
    [Trait("Req", "TECH-31")]
    public void EveryStoreMethod_TakesACancellationTokenLast() =>
        ContractMethods(typeof(IJobStore))
            .Where(m => m.GetParameters() is not [.., { ParameterType: var last }] || last != typeof(CancellationToken))
            .Select(m => m.Name)
            .Should().BeEmpty();

    [Fact]
    [Trait("Req", "TECH-31")]
    public void StoreContract_DeclaresNoPropertiesOrEvents()
    {
        var contract = new[] { typeof(IJobStore) }.Concat(typeof(IJobStore).GetInterfaces()).ToList();

        contract.SelectMany(t => t.GetProperties()).Should().BeEmpty("a property cannot be asynchronous");
        contract.SelectMany(t => t.GetEvents()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-32")]
    public void StoreContract_IsOneInterfaceThatIncludesTheIndex() =>
        typeof(IJobStore).GetInterfaces().Should().Equal(typeof(IJobIndex));

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-43")]
    public void InMemoryStore_IsReachedThroughTheStoreContractAlone()
    {
        var store = typeof(InMemoryJobStore);
        store.GetInterfaces().Should().BeEquivalentTo([typeof(IJobStore), typeof(IJobIndex)]);

        var implemented = store.GetInterfaces()
            .SelectMany(i => store.GetInterfaceMap(i).TargetMethods)
            .ToHashSet();
        store.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => !implemented.Contains(m))
            .Select(m => m.Name)
            .Should().BeEmpty("everything the store offers is part of the contract");
        store.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).Should().BeEmpty();
    }

    private static List<string> NotAsynchronous(Type contract) =>
        ContractMethods(contract)
            .Where(m => !IsAsynchronous(m.ReturnType))
            .Select(m => m.Name)
            .ToList();

    private static IEnumerable<MethodInfo> ContractMethods(Type contract) =>
        new[] { contract }.Concat(contract.GetInterfaces()).SelectMany(t => t.GetMethods());

    private static bool IsAsynchronous(Type returnType)
    {
        var shape = returnType.IsGenericType ? returnType.GetGenericTypeDefinition() : returnType;
        return _asyncReturnTypes.Contains(shape);
    }

    private interface IStoreWithASynchronousMethod : IJobStore
    {
        long Count(string index, string value);
    }
}

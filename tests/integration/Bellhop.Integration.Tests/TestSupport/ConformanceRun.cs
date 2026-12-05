using System.Globalization;
using System.Reflection;
using AwesomeAssertions.Execution;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Xunit.Sdk;
using Xunit.v3;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Runs the conformance suite's tests from inside a test, on the in-memory store, optionally decorated: each test of a
/// suite runs on a new instance of the in-memory test class that derives from it, as xUnit would run it, and its outcome
/// is returned rather than reported.
/// </summary>
internal static class ConformanceRun
{
    /// <summary>Every area suite the package publishes: its public abstract classes that derive from <see cref="StoreConformance"/>.</summary>
    public static IReadOnlyList<Type> Suites { get; } =
        [.. typeof(StoreConformance).Assembly.GetExportedTypes()
            .Where(t => t.IsClass && t.IsAbstract && t.IsSubclassOf(typeof(StoreConformance)))
            .OrderBy(t => t.Name, StringComparer.Ordinal)];

    /// <summary>The test methods <paramref name="suite"/> itself declares, the ones every store's derived class runs.</summary>
    public static IReadOnlyList<MethodInfo> TestsOf(Type suite) =>
        [.. suite.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<FactAttribute>() is not null)
            .OrderBy(m => m.Name, StringComparer.Ordinal)];

    /// <summary>
    /// Runs every test of every suite in <paramref name="suites"/>, each data row on its own, one after another, on stores
    /// wrapped by <paramref name="decorate"/> when it is given, declaring <paramref name="clockStepBack"/> when that is.
    /// </summary>
    public static async Task<IReadOnlyList<ConformanceOutcome>> RunAsync(
        IEnumerable<Type> suites, Func<IJobStore, IJobStore>? decorate, TimeSpan? clockStepBack = null)
    {
        // An assertion that returns a Which, such as Contain(predicate), leaves its chain in the caller's flow for the next
        // Should() to reuse. Every suite test would then share that one chain: a failure there marks it failed, and the
        // caller's next assertion after the run reuses it and passes silently. Taking it here keeps the tests off it.
        AssertionChain.GetOrCreate();
        var outcomes = new List<ConformanceOutcome>();
        foreach (var suite in suites)
        {
            var derived = InMemoryClassOf(suite);
            foreach (var test in TestsOf(suite))
            {
                foreach (var arguments in await RowsAsync(test))
                {
                    outcomes.Add(await RunOneAsync(suite, derived, test, arguments, decorate, clockStepBack));
                }
            }
        }

        return outcomes;
    }

    private static Type InMemoryClassOf(Type suite)
    {
        // Only public classes are xUnit test classes; a test may derive a suite privately to call its methods directly.
        var derived = typeof(ConformanceRun).Assembly.GetTypes().Where(t => t.IsPublic && !t.IsAbstract && t.BaseType == suite).ToList();
        return derived.Count == 1
            ? derived[0]
            : throw new InvalidOperationException($"Bellhop.Tests has {derived.Count} classes that run {suite.Name} on the in-memory store, not one.");
    }

    private static async Task<IReadOnlyList<object?[]>> RowsAsync(MethodInfo test)
    {
        var sources = test.GetCustomAttributes().OfType<IDataAttribute>().ToList();
        if (sources.Count == 0)
        {
            return [[]];
        }

        var rows = new List<object?[]>();
        await using var tracker = new DisposalTracker();
        foreach (var source in sources)
        {
            rows.AddRange((await source.GetData(test, tracker)).Select(r => r.GetData()));
        }

        return rows.Count > 0 ? rows : throw new InvalidOperationException($"{test.DeclaringType!.Name}.{test.Name} has no data row.");
    }

    private static async Task<ConformanceOutcome> RunOneAsync(
        Type suite, Type derived, MethodInfo test, object?[] arguments, Func<IJobStore, IJobStore>? decorate, TimeSpan? clockStepBack)
    {
        var name = $"{suite.Name}.{test.Name}({string.Join(", ", arguments.Select(a => Convert.ToString(a, CultureInfo.InvariantCulture)))})";
        if (test.GetCustomAttribute<FactAttribute>()!.Skip is { } skip)
        {
            return new(name, ConformanceVerdict.Skipped, SkipException.ForSkip(skip));
        }

        var instance = (StoreConformance)Activator.CreateInstance(derived)!;
        if (decorate is not null)
        {
            instance.StoreWrapper = created => new DecoratedConformanceStore(created, decorate, clockStepBack);
        }

        try
        {
            await (Task)test.Invoke(instance, Converted(test, arguments))!;
            return new(name, ConformanceVerdict.Passed, null);
        }
        catch (Exception e) when (Unwrapped(e) is SkipException skipped)
        {
            return new(name, ConformanceVerdict.Skipped, skipped);
        }
        catch (Exception e)
        {
            return new(name, ConformanceVerdict.Failed, Unwrapped(e));
        }
        finally
        {
            if (instance is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else if (instance is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    // InlineData holds what the attribute's constructor took, so a number may need the parameter's own numeric type.
    private static object?[] Converted(MethodInfo test, object?[] arguments)
    {
        var parameters = test.GetParameters();
        return [.. arguments.Select((a, i) => a is null || parameters[i].ParameterType.IsInstanceOfType(a)
            ? a
            : Convert.ChangeType(a, Nullable.GetUnderlyingType(parameters[i].ParameterType) ?? parameters[i].ParameterType, CultureInfo.InvariantCulture))];
    }

    private static Exception Unwrapped(Exception e) => e is TargetInvocationException { InnerException: { } inner } ? inner : e;
}

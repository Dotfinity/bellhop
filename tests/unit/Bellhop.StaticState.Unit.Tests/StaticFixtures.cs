using System.CodeDom.Compiler;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Bellhop.StaticState.Tests;

/// <summary>Static fields that hold shared state, each named for what it holds, which the scan must report.</summary>
internal static class StaticFixtures
{
    internal static int NotReadonly = 1;
    internal static readonly int[] ArrayWithElements = [1, 2];
    internal static readonly List<string> List = ["a"];
    internal static readonly Task CompletedTask = Task.CompletedTask;
    internal static readonly AsyncLocal<int> AsyncLocal = new();
    internal static readonly ThreadLocal<int> ThreadLocal = new();
    internal static readonly ActivitySource ActivitySource = new("Bellhop.StaticState.Tests.Fixture");
    internal static readonly Meter Meter = new("Bellhop.StaticState.Tests.Fixture");
    internal static readonly Settable SettableClass = new();
    internal static readonly Func<int> Closure = CaptureList();
    internal static readonly ReadOnlyCollection<List<int>> WrappedLists = new([[1]]);
    internal static readonly Random Seeded = new(1);
    internal static readonly Func<double> SharedRandom = Random.Shared.NextDouble;

    [ThreadStatic]
    internal static int PerThread;

    [GeneratedCode("Some.Other.Generator", "1.0.0")]
    internal static readonly List<int> FromAnotherGenerator = [1];

    internal static event EventHandler? Changed;

    internal static List<int> Items { get; } = [1];

    internal static void RaiseChanged() => Changed?.Invoke(null, EventArgs.Empty);

    internal static void SetPerThread(int value) => PerThread = value;

    private static Func<int> CaptureList()
    {
        var list = new List<int> { 1 };
        return () => list.Count;
    }

    internal sealed class Settable
    {
        public int Value { get; set; }
    }

    internal static class Generic<T>
    {
        internal static readonly List<T> Items = [];
    }

    /// <summary>Pointers, which the scan must judge by their type and never read through.</summary>
    internal static unsafe class Pointers
    {
        internal static readonly int* Address = null;
        internal static readonly Box Holder = new();

        internal sealed class Box
        {
            internal readonly int* Address;

            public Box() => Address = null;
        }
    }

    internal static class OneOffender
    {
        internal const string Ignored = "constant";
        internal static int Count = 1;
    }
}

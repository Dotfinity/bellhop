using System.Buffers;
using System.CodeDom.Compiler;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.InteropServices;

namespace Bellhop.StaticState.Tests;

/// <summary>Static fields the scan's rule is proved on, each named for what it holds.</summary>
internal static class StaticFixtures
{
    internal const int Constant = 1;

    // Shared state.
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

    // Not shared state.
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    internal static readonly Guid Id = new("6f1c2a52-8d0e-4f43-9a51-0d7f6f0d2b11");
    internal static readonly string Name = string.Concat("fix", "ture");
    internal static readonly int[] Empty = [];
    internal static readonly ReadOnlyCollection<int> Wrapped = new([1, 2]);
    internal static readonly ReadOnlyDictionary<string, string> EmptyDictionary = ReadOnlyDictionary<string, string>.Empty;
    internal static readonly FrozenSet<string> Frozen = new[] { "a", "b" }.ToFrozenSet();
    internal static readonly FrozenDictionary<string, TimeSpan> FrozenMap = new Dictionary<string, TimeSpan> { ["a"] = TimeSpan.Zero }.ToFrozenDictionary();
    internal static readonly ImmutableArray<int> Immutable = [1, 2];
    internal static readonly ImmutableArray<int> DefaultImmutable = ImmutableCollectionsMarshal.AsImmutableArray<int>(null);
    internal static readonly IReadOnlyList<string> CollectionExpression = ["a", "b"];
    internal static readonly KeyValuePair<string, int> Pair = new("a", 1);
    internal static readonly Point Record = new(1, "a");
    internal static readonly Node Cycle = new();
    internal static readonly Type Reflected = typeof(StaticFixtures);
    internal static readonly SearchValues<char> Letters = SearchValues.Create("abc");

    [GeneratedCode("Microsoft.Extensions.Logging.Generators", "10.0.0")]
    internal static readonly List<int> FromTheLoggingGenerator = [1];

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

    internal sealed record Point(int X, string Label);

    internal sealed class Node
    {
        public Node() => Next = this;

        public Node Next { get; }
    }

    /// <summary>Lambdas; those in methods are cached by the compiler in static fields that are not readonly.</summary>
    internal static class Lambdas
    {
        internal static readonly Func<int, int> Square = x => x * x;
        internal static readonly IComparer<string> ByLength = Comparer<string>.Create(static (a, b) => a.Length.CompareTo(b.Length));
        internal static readonly Func<string, int> MethodGroup = int.Parse;

        internal static Func<int, int> Cube() => x => x * x * x;

        internal static Func<string, int> Parser() => int.Parse;
    }

    internal static class Generic<T>
    {
        internal static readonly TimeSpan Readable = TimeSpan.FromSeconds(1);
        internal static readonly List<T> Items = [];
    }

    /// <summary>Pointers, which the scan must judge by their type and never read through.</summary>
    internal static unsafe class Pointers
    {
        internal static readonly int* Address = null;
        internal static readonly delegate*<int> Function = &Zero;
        internal static readonly Box Holder = new();

        private static int Zero() => 0;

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

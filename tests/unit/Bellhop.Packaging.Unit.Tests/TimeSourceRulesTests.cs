using System.Reflection;
using Bellhop.Packaging.Tests.TestSupport;

namespace Bellhop.Packaging.Tests;

/// <summary>
/// The build bans every clock but TimeProvider through src/BannedSymbols.txt. The analyzer ignores an id that names
/// no symbol, so a typo would silently unban an API; these tests catch that and a dropped entry.
/// </summary>
public sealed class TimeSourceRulesTests
{
    private const BindingFlags _public = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static readonly string _bannedSymbolsPath = Path.Combine(Repository.Root, "src", "BannedSymbols.txt");

    private static readonly Assembly[] _runtime =
    [
        typeof(object).Assembly,
        typeof(System.Diagnostics.Stopwatch).Assembly,
        typeof(System.Timers.Timer).Assembly,
        typeof(PeriodicTimer).Assembly,
        typeof(Thread).Assembly,
        typeof(Barrier).Assembly,
        typeof(System.Collections.Concurrent.BlockingCollection<>).Assembly,
    ];

    private static readonly Type[] _timeoutTypes = [typeof(TimeSpan), typeof(int), typeof(uint), typeof(long)];

    private static readonly string[] _timeoutNames = ["timeout", "delay", "dueTime", "period"];

    private static readonly string[] _waitNamespaces = ["System.Threading", "System.Threading.Tasks", "System.Collections.Concurrent"];

    [Fact]
    [Trait("Req", "TECH-12")]
    public void BannedSymbols_CoverEveryClockTimerAndDelayThatBypassesTheTimeProvider()
    {
        string[] required =
        [
            "P:System.DateTime.Now",
            "P:System.DateTime.UtcNow",
            "P:System.DateTimeOffset.Now",
            "P:System.DateTimeOffset.UtcNow",
            "P:System.Environment.TickCount",
            "P:System.Environment.TickCount64",
            "T:System.Diagnostics.Stopwatch",
            "T:System.Threading.Timer",
            "T:System.Timers.Timer",
            "M:System.Threading.PeriodicTimer.#ctor(System.TimeSpan)",
            "M:System.Threading.Tasks.Task.Delay(System.TimeSpan)",
            "M:System.Threading.Tasks.Task.Delay(System.TimeSpan,System.Threading.CancellationToken)",
            "M:System.Threading.Tasks.Task.Delay(System.Int32)",
            "M:System.Threading.Tasks.Task.Delay(System.Int32,System.Threading.CancellationToken)",
            "M:System.Threading.CancellationTokenSource.#ctor(System.TimeSpan)",
            "M:System.Threading.CancellationTokenSource.CancelAfter(System.TimeSpan)",
            "M:System.Threading.Thread.Sleep(System.Int32)",
            "M:System.Threading.SemaphoreSlim.WaitAsync(System.TimeSpan,System.Threading.CancellationToken)",
            "M:System.Threading.Tasks.Task.WaitAny(System.Threading.Tasks.Task[],System.TimeSpan)",
            "M:System.Threading.SpinWait.SpinUntil(System.Func{System.Boolean},System.Int32)",
            "M:System.Threading.Thread.Join(System.TimeSpan)",
            "P:System.TimeProvider.System",
        ];

        BannedIds().Should().Contain(required);
    }

    /// <summary>
    /// A wait with a timeout runs a real-time timer, so under a fake clock it ends in real time, not when the clock is
    /// advanced. Every such overload in the runtime's threading namespaces must be banned unless it takes the provider.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-12")]
    public void EveryTimedWaitInTheRuntime_IsBanned()
    {
        var banned = BannedIds().ToHashSet(StringComparer.Ordinal);
        var bannedTypes = banned.Where(id => id.StartsWith("T:", StringComparison.Ordinal)).Select(id => id[2..]).ToHashSet();

        // ITimer is what TimeProvider.CreateTimer returns, so its Change follows the provider.
        string[] followTheProvider = ["M:System.Threading.ITimer.Change(System.TimeSpan,System.TimeSpan)"];

        var timedWaits = _runtime.Distinct()
            .SelectMany(a => a.GetExportedTypes())
            .Where(t => _waitNamespaces.Contains(t.Namespace) && !bannedTypes.Contains(TypeName(t)))
            .SelectMany(t => t.GetMembers(_public | BindingFlags.DeclaredOnly).OfType<MethodBase>())
            .Where(IsTimedWait)
            .Select(MemberId)
            .Except(followTheProvider)
            .ToList();

        timedWaits.Should().NotBeEmpty();
        timedWaits.Where(id => !banned.Contains(id)).Should().BeEmpty("a timed wait ignores the TimeProvider");
    }

    [Fact]
    [Trait("Req", "TECH-12")]
    public void EveryBannedSymbol_NamesARealApi()
    {
        var banned = BannedIds();

        banned.Should().NotBeEmpty();
        banned.Where(id => !Resolves(id)).Should().BeEmpty("the analyzer silently ignores an id that names nothing");
    }

    [Fact]
    [Trait("Req", "TECH-12")]
    public void TimeProviderOverloads_AreNotBanned() =>
        BannedIds().Should().NotContain(id => id.Contains("System.TimeProvider)", StringComparison.Ordinal)
            || id.Contains("System.TimeProvider,", StringComparison.Ordinal));

    [Fact]
    [Trait("Req", "TECH-12")]
    public void EveryPackage_BuildsWithTheBannedApiAnalyzer()
    {
        var projects = Repository.PackableProjects;

        projects.Should().NotBeEmpty();
        projects.Where(p => !File.ReadAllText(Repository.AssetsFile(p))
                .Contains("Microsoft.CodeAnalysis.BannedApiAnalyzers/", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-12")]
    [InlineData("P:System.DateTime.UtcNoww")]
    [InlineData("T:System.Diagnostics.StopWatch")]
    [InlineData("M:System.Threading.Tasks.Task.Delay(System.TimeSpan,System.Int32)")]
    [InlineData("M:System.Threading.PeriodicTimer.#ctor(System.Int32)")]
    [InlineData("M:System.Threading.SpinWait.SpinUntil(System.Func`1,System.Int32)")]
    [InlineData("M:System.Threading.Monitor.TryEnter(System.Object,System.Int32,System.Boolean)")]
    public void MisspelledId_DoesNotResolve(string id) => Resolves(id).Should().BeFalse();

    [Theory]
    [Trait("Req", "TECH-12")]
    [InlineData("M:System.Threading.SpinWait.SpinUntil(System.Func{System.Boolean},System.Int32)")]
    [InlineData("M:System.Threading.Monitor.TryEnter(System.Object,System.Int32,System.Boolean@)")]
    [InlineData("M:System.Collections.Concurrent.BlockingCollection`1.TryTakeFromAny(System.Collections.Concurrent.BlockingCollection{`0}[],`0@,System.Int32)")]
    [InlineData("M:System.Threading.CancellationTokenSource.#ctor(System.TimeSpan)")]
    [InlineData("P:System.DateTime.UtcNow")]
    [InlineData("T:System.Threading.Tasks.Task`1")]
    public void DocumentationId_OfARealApi_Resolves(string id) => Resolves(id).Should().BeTrue();

    private static List<string> BannedIds() =>
        File.ReadAllLines(_bannedSymbolsPath)
            .Select(line => line.Split(';')[0].Trim())
            .Where(id => id.Length > 0 && !id.StartsWith("//", StringComparison.Ordinal))
            .ToList();

    /// <summary>Whether the id is the documentation id of a public type or member, which is what the analyzer matches.</summary>
    private static bool Resolves(string id)
    {
        var open = id.IndexOf('(', StringComparison.Ordinal);
        var name = open < 0 ? id[2..] : id[2..open];
        var typeName = id[0] == 'T' ? name : name[..name.LastIndexOf('.')];
        var type = _runtime.Select(a => a.GetType(typeName)).FirstOrDefault(t => t is not null);
        return type is not null
            && (id[0] == 'T'
                ? MemberId(type) == id
                : type.GetMembers(_public | BindingFlags.DeclaredOnly).Any(m => MemberId(m) == id));
    }

    private static bool IsTimedWait(MethodBase method)
    {
        var parameters = method.GetParameters();
        return !parameters.Any(p => p.ParameterType == typeof(TimeProvider))
            && parameters.Any(p => _timeoutTypes.Contains(p.ParameterType) && p.Name is { } name
                && _timeoutNames.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The C# documentation id, as BannedSymbols.txt writes it.</summary>
    private static string MemberId(MemberInfo member) => member switch
    {
        Type t => $"T:{TypeName(t)}",
        PropertyInfo p => $"P:{TypeName(p.DeclaringType!)}.{p.Name}",
        MethodBase m => $"M:{TypeName(m.DeclaringType!)}.{(m.IsConstructor ? "#ctor" : m.Name)}"
            + (m.IsGenericMethod ? $"``{m.GetGenericArguments().Length}" : "")
            + (m.GetParameters() is { Length: > 0 } ps ? $"({string.Join(",", ps.Select(p => ParameterId(p.ParameterType)))})" : ""),
        _ => $"?:{member.Name}",
    };

    private static string TypeName(Type type) => type.FullName!.Replace('+', '.');

    private static string ParameterId(Type type) => type switch
    {
        { IsByRef: true } => ParameterId(type.GetElementType()!) + "@",
        { IsArray: true } => ParameterId(type.GetElementType()!) + "[]",
        { IsGenericParameter: true } => (type.DeclaringMethod is null ? "`" : "``") + type.GenericParameterPosition,
        { IsGenericType: true } => $"{TypeName(type.GetGenericTypeDefinition()).Split('`')[0]}{{{string.Join(",", type.GetGenericArguments().Select(ParameterId))}}}",
        _ => TypeName(type),
    };
}

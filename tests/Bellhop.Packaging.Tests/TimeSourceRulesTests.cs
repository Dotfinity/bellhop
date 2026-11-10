using System.Reflection;

namespace Bellhop.Packaging.Tests;

/// <summary>
/// The build bans every clock but TimeProvider through src/BannedSymbols.txt. The analyzer ignores an id that names
/// no symbol, so a typo would silently unban an API; these tests catch that and a dropped entry.
/// </summary>
public sealed class TimeSourceRulesTests
{
    private static readonly string BannedSymbolsPath = Path.Combine(Repository.Root, "src", "BannedSymbols.txt");

    private static readonly Assembly[] Runtime =
    [
        typeof(object).Assembly,
        typeof(System.Diagnostics.Stopwatch).Assembly,
        typeof(System.Timers.Timer).Assembly,
        typeof(PeriodicTimer).Assembly,
        typeof(Thread).Assembly,
    ];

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
        ];

        BannedIds().Should().Contain(required);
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
        BannedIds().Should().NotContain(id => id.Contains("TimeProvider", StringComparison.Ordinal));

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
    public void MisspelledId_DoesNotResolve(string id) => Resolves(id).Should().BeFalse();

    private static List<string> BannedIds() =>
        File.ReadAllLines(BannedSymbolsPath)
            .Select(line => line.Split(';')[0].Trim())
            .Where(id => id.Length > 0 && !id.StartsWith("//", StringComparison.Ordinal))
            .ToList();

    private static bool Resolves(string id)
    {
        var kind = id[0];
        var name = id[2..];
        Type[] parameters = [];
        var open = name.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0)
        {
            var types = name[(open + 1)..^1].Split(',').Select(FindType).ToArray();
            if (types.Any(t => t is null))
            {
                return false;
            }

            parameters = types!;
            name = name[..open];
        }

        if (kind == 'T')
        {
            return FindType(name) is not null;
        }

        var dot = name.LastIndexOf('.');
        var type = FindType(name[..dot]);
        var member = name[(dot + 1)..];
        const BindingFlags Any = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
        return (kind, type) switch
        {
            (_, null) => false,
            ('P', _) => type.GetProperty(member, Any) is not null,
            ('M', _) when member == "#ctor" => type.GetConstructor(parameters) is not null,
            ('M', _) => type.GetMethod(member, Any, parameters) is not null,
            _ => false,
        };
    }

    private static Type? FindType(string name) =>
        Runtime.Select(a => a.GetType(name)).FirstOrDefault(t => t is not null);
}

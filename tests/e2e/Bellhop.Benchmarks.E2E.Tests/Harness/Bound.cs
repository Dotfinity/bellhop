using System.Globalization;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>A measure's pass condition on its statistic: strictly below a limit, or at least a limit.</summary>
public sealed record Bound(double Limit, string Unit, bool AtLeast)
{
    /// <summary>Passes when the value is strictly below <paramref name="limit"/>.</summary>
    public static Bound Below(double limit, string unit) => new(limit, unit, AtLeast: false);

    /// <summary>Passes when the value is <paramref name="limit"/> or more.</summary>
    public static Bound NotBelow(double limit, string unit) => new(limit, unit, AtLeast: true);

    /// <summary>The condition as text, such as "&lt; 2 ms".</summary>
    public string Text => string.Create(CultureInfo.InvariantCulture, $"{(AtLeast ? "≥" : "<")} {Limit:0.###} {Unit}");

    public bool IsMet(double value) => AtLeast ? value >= Limit : value < Limit;
}

using System.Globalization;
using System.Reflection;
using Bellhop.Dashboard.Security;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// Enum values and names never change, as in the core's EnumValuesTests. A failure here is a breaking change: add a
/// member with a new value instead of renaming or renumbering one.
/// </summary>
public sealed class EnumValuesTests
{
    private static readonly Dictionary<Type, string> _pinned = new()
    {
        [typeof(DashboardPermission)] = "None=0 View=1 Operate=2",
    };

    [Fact]
    [Trait("Req", "NFR-20")]
    public void EveryEnumInTheDashboard_IsPinned() =>
        typeof(DashboardPermission).Assembly.GetTypes().Where(type => type.IsEnum).Select(type => type.FullName).Should().BeEquivalentTo(_pinned.Keys.Select(type => type.FullName));

    [Fact]
    [Trait("Req", "NFR-20")]
    public void EnumNamesAndValues_NeverChange()
    {
        foreach (var (type, expected) in _pinned)
        {
            Describe(type).Should().Be(expected, $"{type.Name}'s names and values are a contract");
        }
    }

    private static string Describe(Type type) =>
        string.Join(
            " ",
            type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Select(field => (field.Name, Value: Convert.ToInt64(field.GetRawConstantValue(), CultureInfo.InvariantCulture)))
                .OrderBy(member => member.Value)
                .ThenBy(member => member.Name, StringComparer.Ordinal)
                .Select(member => string.Create(CultureInfo.InvariantCulture, $"{member.Name}={member.Value}")));
}

using System.Reflection;
using Bellhop.Logging;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Logging;

public sealed class LogCatalogueTests
{
    // Stories built in parallel pick event ids on their own; a rebase compiles both sets, so only this catches a clash.
    [Fact]
    [Trait("Req", "NFR-51")]
    public void EachEventId_NamesOneEvent()
    {
        var events = typeof(BellhopLog)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Select(method => method.GetCustomAttribute<LoggerMessageAttribute>())
            .OfType<LoggerMessageAttribute>()
            .ToList();

        events.Should().NotBeEmpty();
        events.GroupBy(e => e.EventId).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(", ", g.Select(e => e.EventName))}")
            .Should().BeEmpty();
        events.GroupBy(e => e.EventName).Where(g => g.Count() > 1).Select(g => g.Key).Should().BeEmpty();
    }
}

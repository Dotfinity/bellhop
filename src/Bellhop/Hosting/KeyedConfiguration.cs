namespace Bellhop.Hosting;

/// <summary>
/// A configuration section of one child section per entry, keyed by the entry's name, as read before any entry is
/// checked. Read through IOptionsMonitor, so a reload of the configuration gives a new instance.
/// </summary>
internal abstract class KeyedConfiguration
{
    /// <summary>The entries, in the order configuration lists them.</summary>
    public List<ConfigurationEntry> Entries { get; } = [];
}

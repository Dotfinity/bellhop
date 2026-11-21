using Bellhop.Hosting;

namespace Bellhop.Notifications;

/// <summary>
/// The notification rules of configuration section <c>Bellhop:Notifications:Rules</c> as read, one entry per rule, before
/// any is checked. Read through IOptionsMonitor, so a reload of the configuration gives a new instance.
/// </summary>
internal sealed class NotificationRulesConfiguration : KeyedConfiguration
{
    /// <summary>The configuration section the rules are read from: one child section per rule, named after it.</summary>
    public const string SectionPath = "Bellhop:Notifications:Rules";
}

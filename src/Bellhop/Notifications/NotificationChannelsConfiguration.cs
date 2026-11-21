using Bellhop.Hosting;

namespace Bellhop.Notifications;

/// <summary>
/// The notification channels of configuration section <c>Bellhop:Notifications:Channels</c> as read, one entry per
/// channel, before any is checked. Read once, when the node starts.
/// </summary>
internal sealed class NotificationChannelsConfiguration : KeyedConfiguration
{
    /// <summary>The configuration section the channels are read from: one child section per channel, named after it.</summary>
    public const string SectionPath = "Bellhop:Notifications:Channels";
}

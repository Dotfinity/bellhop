using System.Collections.Frozen;
using Bellhop.Hosting;
using Bellhop.Http;
using Microsoft.Extensions.Options;

namespace Bellhop.Notifications;

/// <summary>
/// The notification channels an alerts node sends through: those defined in code with
/// <see cref="BellhopAlertsBuilder.AddChannel"/> and those of configuration section <c>Bellhop:Notifications:Channels</c>.
/// A channel defined in both is the code's, as a whole. Read once, on first use, which the node's start makes, so a
/// channel that is not valid fails the start before the store is touched; a reload of the configuration changes none.
/// </summary>
/// <remarks>Thread-safe once built.</remarks>
internal sealed class NotificationChannels(
    BellhopRegistration registration,
    IOptions<NotificationChannelsConfiguration> configuration,
    IOptions<HttpJobClients> clients)
{
    private readonly Lazy<FrozenDictionary<string, NotificationChannel>> _channels = new(() => Build(registration, configuration, clients));

    /// <summary>The channels, by name, ignoring case.</summary>
    /// <exception cref="InvalidOperationException">At first use: a channel is not valid; the message names each one and its problem.</exception>
    public IReadOnlyDictionary<string, NotificationChannel> Current => _channels.Value;

    /// <summary>The channel of that name, ignoring case; null when none is defined.</summary>
    public NotificationChannel? Find(string name) => _channels.Value.GetValueOrDefault(name);

    private static FrozenDictionary<string, NotificationChannel> Build(
        BellhopRegistration registration, IOptions<NotificationChannelsConfiguration> configuration, IOptions<HttpJobClients> clients)
    {
        var problems = new List<string>();
        var channels = new Dictionary<string, (NotificationChannel Channel, bool InCode)>(NotificationChannel.NameComparer);
        foreach (var entry in configuration.Value.Entries)
        {
            if (ConfiguredNotificationChannelReader.TryBuild(entry, out var channel, out var problem))
            {
                channels[channel.Name] = (channel, false);
            }
            else
            {
                problems.Add(problem);
            }
        }

        // The code's definition replaces the configuration's as a whole, the same precedence as the rules'.
        foreach (var channel in registration.NotificationChannels)
        {
            channels[channel.Name] = (channel, true);
        }

        var optedIn = clients.Value.Names;
        foreach (var (channel, inCode) in channels.Values.OrderBy(c => c.Channel.Name, StringComparer.Ordinal))
        {
            if (channel.FindClientProblem(optedIn) is { } problem)
            {
                problems.Add(inCode
                    ? $"The notification channel {ConfigurationText.Quote(channel.Name)} {problem}"
                    : ConfiguredNotificationChannelReader.Describe(channel.Name, problem));
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Bellhop's notification channels are not defined correctly: {string.Join(" ", problems)}");
        }

        return channels.ToFrozenDictionary(c => c.Key, c => c.Value.Channel, NotificationChannel.NameComparer);
    }
}

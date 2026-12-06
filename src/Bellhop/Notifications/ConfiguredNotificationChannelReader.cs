using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Bellhop.Hosting;
using Bellhop.Http;

namespace Bellhop.Notifications;

/// <summary>Builds a notification channel from its entry under <c>Bellhop:Notifications:Channels</c>.</summary>
/// <remarks>
/// <para>
/// An entry's key is the channel's name, and its settings are single values: <c>Type</c>, a
/// <see cref="NotificationChannelType"/> by name, is required; <c>Url</c> is required for the webhook types and
/// <c>ClientName</c> optional for them; the Logger channel takes neither.
/// </para>
/// <para>
/// Keys ignore case, as configuration does; a key Bellhop does not read is a problem, so a misspelt setting is never
/// silently left out. The URL is a secret and is never quoted; other values are quoted with their control characters
/// escaped.
/// </para>
/// </remarks>
internal static class ConfiguredNotificationChannelReader
{
    private static readonly ImmutableArray<string> _keys =
    [
        nameof(NotificationChannel.Type),
        nameof(NotificationChannel.Url),
        nameof(NotificationChannel.ClientName),
    ];

    /// <summary>Builds the entry's channel; false, with what is wrong, when the entry does not describe a valid one.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="channel">The channel, when the entry is valid.</param>
    /// <param name="problem">The problem, a sentence that names the channel, when it is not.</param>
    public static bool TryBuild(ConfigurationEntry entry, [NotNullWhen(true)] out NotificationChannel? channel, [NotNullWhen(false)] out string? problem)
    {
        channel = null;
        problem = FindProblem(entry, ref channel) is { } found ? Describe(entry.Name, found) : null;
        return problem is null;
    }

    /// <summary>The sentence that reports a problem of a configured channel.</summary>
    public static string Describe(string name, string problem) =>
        $"The notification channel {ConfigurationText.Quote(name)} in configuration section {NotificationChannelsConfiguration.SectionPath} {problem}";

    private static string? FindProblem(ConfigurationEntry entry, ref NotificationChannel? channel)
    {
        var settings = entry.Settings;
        if (settings.Keys.FirstOrDefault(key => !_keys.Contains(key, StringComparer.OrdinalIgnoreCase)) is { } unknown)
        {
            return $"has the setting {ConfigurationText.Quote(unknown)}, which Bellhop does not read. The settings of a channel are single values: " +
                $"{string.Join(", ", _keys)}.";
        }

        var types = string.Join(", ", Enum.GetNames<NotificationChannelType>());
        if (!settings.TryGetValue(nameof(NotificationChannel.Type), out var typeText))
        {
            return $"has no {nameof(NotificationChannel.Type)}: set it to one of {types}.";
        }

        if (!ConfigurationText.TryReadEnumName<NotificationChannelType>(typeText, out var type))
        {
            return $"has the {nameof(NotificationChannel.Type)} {ConfigurationText.Quote(typeText)}, which is not one of {types}.";
        }

        Uri? url = null;
        if (settings.TryGetValue(nameof(NotificationChannel.Url), out var urlText) && !Uri.TryCreate(urlText.Trim(), UriKind.Absolute, out url))
        {
            return $"has a {nameof(NotificationChannel.Url)} that is not an absolute http or https URL.";
        }

        var hasClient = settings.TryGetValue(nameof(NotificationChannel.ClientName), out var clientName);
        if (hasClient && type is NotificationChannelType.Logger)
        {
            return $"has a {nameof(NotificationChannel.ClientName)}, which the {type} channel does not read: leave it out.";
        }

        var built = new NotificationChannel
        {
            Name = entry.Name,
            Type = type,
            Url = url,
            ClientName = hasClient ? clientName!.Trim() : HttpRequestJob.DefaultClientName,
        };

        if (built.FindProblem() is { } channelProblem)
        {
            return channelProblem;
        }

        channel = built;
        return null;
    }
}

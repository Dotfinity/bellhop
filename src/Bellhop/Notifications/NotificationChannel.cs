using System.Text;
using Bellhop.Hosting;
using Bellhop.Http;
using Bellhop.Storage;

namespace Bellhop.Notifications;

/// <summary>
/// A notification channel: where the deliveries of the rules that name it go. A channel is defined in code, with
/// <see cref="BellhopAlertsBuilder.AddChannel"/>, or in configuration section <c>Bellhop:Notifications:Channels</c>; a
/// channel defined in both is the code's, as a whole. Channels are read once, when the node starts.
/// </summary>
/// <remarks>
/// <para>
/// A webhook channel's <see cref="Url"/> lets anyone who holds it post, so Bellhop treats it as a secret: logs, stored
/// errors, exception messages, the dashboard and <see cref="object.ToString"/> name at most its host. It goes only to a
/// host <see cref="BellhopOptions.DestinationAllowlist"/> permits, under the same rules as an HTTP job's request, and is
/// sent through the named HttpClient registration <see cref="ClientName"/>.
/// </para>
/// <para>The channel's name and type are not secret.</para>
/// </remarks>
public sealed record NotificationChannel
{
    /// <summary>The longest <see cref="Url"/> a channel may have.</summary>
    public const int MaxUrlLength = 2048;

    /// <summary>
    /// Gets the channel's name, which rules name in <see cref="NotificationRule.Channel"/>: unique among the channels,
    /// compared ignoring case as configuration keys are.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>Gets how the channel delivers.</summary>
    public required NotificationChannelType Type { get; init; }

    /// <summary>
    /// Gets the webhook URL, absolute http or https without user information, for <see cref="NotificationChannelType.Webhook"/>,
    /// <see cref="NotificationChannelType.Slack"/> and <see cref="NotificationChannelType.Teams"/>; null for
    /// <see cref="NotificationChannelType.Logger"/>. A secret: see the remarks.
    /// </summary>
    public Uri? Url { get; init; }

    /// <summary>
    /// Gets the named HttpClient registration a webhook channel sends through, one opted in with
    /// <c>UseForBellhopHttpJobs()</c>; <see cref="HttpRequestJob.DefaultClientName"/>, which <c>AddAlerts</c> registers, by
    /// default. Credentials a webhook needs go on that registration, never in the URL. The Logger channel reads none.
    /// </summary>
    public string ClientName { get; init; } = HttpRequestJob.DefaultClientName;

    /// <summary>Compares channel names: ignoring case, as configuration keys are.</summary>
    internal static StringComparer NameComparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>Whether the channel posts to a webhook, and so reads <see cref="Url"/> and <see cref="ClientName"/>.</summary>
    internal bool IsWebhook => Type is NotificationChannelType.Webhook or NotificationChannelType.Slack or NotificationChannelType.Teams;

    /// <summary>The URL's host, as the outbound rules compare it, which is all of the URL Bellhop ever shows; null without one.</summary>
    internal string? Host => Url is { IsAbsoluteUri: true } url ? OutboundAllowlist.Canonical(url, out _) : null;

    /// <summary>
    /// What is wrong with the channel, as the end of a sentence that starts with its name; null when it is valid. It never
    /// quotes the URL, which is a secret, and quotes other values with their control characters escaped.
    /// </summary>
    internal string? FindProblem()
    {
        if (Name is null)
        {
            return "has no name: set it to the channel's name, unique among the channels.";
        }

        if (NewJob.FindIdentifierProblem(Name, NotificationRule.MaxNameLength) is { } nameProblem)
        {
            return $"has a name no store can keep: {nameProblem}";
        }

        if (!Enum.IsDefined(Type))
        {
            return $"has the type {(int)Type}, which is not one of {string.Join(", ", Enum.GetNames<NotificationChannelType>())}.";
        }

        if (!IsWebhook)
        {
            return Url is not null ? $"has a {nameof(Url)}, which the {Type} channel does not read: leave it out."
                : !string.Equals(ClientName, HttpRequestJob.DefaultClientName, StringComparison.Ordinal)
                    ? $"has a {nameof(ClientName)}, which the {Type} channel does not read: leave it out."
                : null;
        }

        if (Url is null)
        {
            return $"has no {nameof(Url)}: set it to the {Type} webhook's URL, an absolute http or https URL.";
        }

        if (!Url.IsAbsoluteUri || Url.Scheme is not ("http" or "https"))
        {
            return $"has a {nameof(Url)} that is not an absolute http or https URL.";
        }

        if (Url.OriginalString.Length > MaxUrlLength)
        {
            return $"has a {nameof(Url)} of {Url.OriginalString.Length} characters; at most {MaxUrlLength} are allowed.";
        }

        if (Url.UserInfo.Length > 0)
        {
            return $"has a {nameof(Url)} with user information. Credentials go on the named HttpClient registration the channel " +
                $"sends through ({nameof(ClientName)}), in a delegating handler or its default request headers, never in the URL.";
        }

        if (string.IsNullOrWhiteSpace(ClientName))
        {
            return $"has no {nameof(ClientName)}: leave it out for the \"{HttpRequestJob.DefaultClientName}\" client, or name a " +
                "registration opted in with UseForBellhopHttpJobs().";
        }

        return null;
    }

    /// <summary>The problem of a webhook channel whose client is not opted in, at start; null when it is.</summary>
    internal string? FindClientProblem(IReadOnlySet<string> optedIn) =>
        !IsWebhook || optedIn.Contains(ClientName) ? null
        : $"sends through the HttpClient registration {ConfigurationText.Quote(ClientName)}, which is not opted in for Bellhop's " +
            $"outbound requests. Register it with services.AddHttpClient(name).UseForBellhopHttpJobs(), or leave " +
            $"{nameof(ClientName)} out for the \"{HttpRequestJob.DefaultClientName}\" client that AddAlerts registers.";

    // The URL is a secret: only its host is printed.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(nameof(Name)).Append(" = ").Append(Name is null ? null : ConfigurationText.Escape(Name))
            .Append(", ").Append(nameof(Type)).Append(" = ").Append(Type);
        if (IsWebhook)
        {
            builder.Append(", ").Append(nameof(Host)).Append(" = ").Append(Host)
                .Append(", ").Append(nameof(ClientName)).Append(" = ").Append(ClientName is null ? null : ConfigurationText.Escape(ClientName));
        }

        return true;
    }
}

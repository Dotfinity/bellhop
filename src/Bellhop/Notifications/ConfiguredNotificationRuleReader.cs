using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Bellhop.Hosting;

namespace Bellhop.Notifications;

/// <summary>Builds a notification rule from its entry under <c>Bellhop:Notifications:Rules</c>.</summary>
/// <remarks>
/// <para>
/// An entry's key is the rule's name, and its settings are single values: <c>Trigger</c>, a
/// <see cref="NotificationTrigger"/> by name, and <c>Channel</c> are required; <c>Threshold</c>, a number, and
/// <c>Window</c> and <c>Tolerance</c>, durations, are set as the trigger reads them; <c>Template</c> and
/// <c>Cooldown</c>, a duration, are optional. A duration is written as <c>[d.]hh:mm:ss</c>, such as <c>00:10:00</c>,
/// so a bare number is never read as days.
/// </para>
/// <para>
/// Keys ignore case, as configuration does; a key Bellhop does not read is a problem, so a misspelt setting is never
/// silently left out. Values are quoted with their control characters escaped, so a problem's message never carries
/// one into a log.
/// </para>
/// </remarks>
internal static class ConfiguredNotificationRuleReader
{
    private static readonly ImmutableArray<string> _keys =
    [
        nameof(NotificationRule.Trigger),
        nameof(NotificationRule.Channel),
        nameof(NotificationRule.Threshold),
        nameof(NotificationRule.Window),
        nameof(NotificationRule.Tolerance),
        nameof(NotificationRule.Template),
        nameof(NotificationRule.Cooldown),
    ];

    /// <summary>Builds the entry's rule; false, with what is wrong, when the entry does not describe a valid one.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="rule">The rule, when the entry is valid.</param>
    /// <param name="problem">The problem, a sentence that names the rule, when it is not.</param>
    public static bool TryBuild(ConfigurationEntry entry, [NotNullWhen(true)] out NotificationRule? rule, [NotNullWhen(false)] out string? problem)
    {
        rule = null;
        problem = FindProblem(entry, ref rule) is { } found
            ? $"The notification rule {ConfigurationText.Quote(entry.Name)} in configuration section {NotificationRulesConfiguration.SectionPath} {found}"
            : null;
        return problem is null;
    }

    private static string? FindProblem(ConfigurationEntry entry, ref NotificationRule? rule)
    {
        var settings = entry.Settings;
        if (settings.Keys.FirstOrDefault(key => !_keys.Contains(key, StringComparer.OrdinalIgnoreCase)) is { } unknown)
        {
            return $"has the setting {ConfigurationText.Quote(unknown)}, which Bellhop does not read. The settings of a rule are single values: " +
                $"{string.Join(", ", _keys)}.";
        }

        if (!settings.TryGetValue(nameof(NotificationRule.Trigger), out var triggerText))
        {
            return $"has no {nameof(NotificationRule.Trigger)}: set it to one of {string.Join(", ", Enum.GetNames<NotificationTrigger>())}.";
        }

        if (!ConfigurationText.TryReadEnumName<NotificationTrigger>(triggerText, out var trigger))
        {
            return $"has the {nameof(NotificationRule.Trigger)} {ConfigurationText.Quote(triggerText)}, which is not one of " +
                $"{string.Join(", ", Enum.GetNames<NotificationTrigger>())}.";
        }

        if (!settings.TryGetValue(nameof(NotificationRule.Channel), out var channel))
        {
            return $"has no {nameof(NotificationRule.Channel)}: set it to the name of the channel to notify.";
        }

        string? problem = null;
        var threshold = ReadNumber(settings, nameof(NotificationRule.Threshold), ref problem);
        var window = ReadDuration(settings, nameof(NotificationRule.Window), ref problem);
        var tolerance = ReadDuration(settings, nameof(NotificationRule.Tolerance), ref problem);
        var cooldown = ReadDuration(settings, nameof(NotificationRule.Cooldown), ref problem);
        if (problem is not null)
        {
            return problem;
        }

        var built = new NotificationRule
        {
            Name = entry.Name,
            Trigger = trigger,
            Channel = channel,
            Threshold = threshold,
            Window = window,
            Tolerance = tolerance,
            Template = settings.GetValueOrDefault(nameof(NotificationRule.Template)),
            Cooldown = cooldown ?? NotificationRule.DefaultCooldown,
        };

        if (built.FindProblem() is { } ruleProblem)
        {
            return ruleProblem;
        }

        rule = built;
        return null;
    }

    private static double? ReadNumber(IReadOnlyDictionary<string, string> settings, string key, ref string? problem)
    {
        if (problem is not null || !settings.TryGetValue(key, out var text))
        {
            return null;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
        {
            return value;
        }

        problem = $"has the {key} {ConfigurationText.Quote(text)}, which is not a number, such as 5 or 0.25.";
        return null;
    }

    // Hours and minutes are required, so a bare number, which TimeSpan parsing reads as days, is refused.
    private static TimeSpan? ReadDuration(IReadOnlyDictionary<string, string> settings, string key, ref string? problem)
    {
        if (problem is not null || !settings.TryGetValue(key, out var text))
        {
            return null;
        }

        if (text.Contains(':', StringComparison.Ordinal) && TimeSpan.TryParseExact(text.Trim(), "c", CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        problem = $"has the {key} {ConfigurationText.Quote(text)}, which is not a duration written as [d.]hh:mm:ss, such as 00:10:00.";
        return null;
    }
}

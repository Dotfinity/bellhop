using System.Globalization;
using Bellhop.Storage;

namespace Bellhop.Notifications;

/// <summary>
/// A notification rule: what it watches, when it fires, the channel it notifies and how often. A rule is defined in
/// code, with <see cref="BellhopAlertsBuilder.AddRule"/>, or in configuration section <c>Bellhop:Notifications:Rules</c>;
/// a rule defined in both is the code's, as a whole.
/// </summary>
/// <remarks>
/// <para>
/// Which of <see cref="Threshold"/>, <see cref="Window"/> and <see cref="Tolerance"/> a rule sets depends on its
/// <see cref="Trigger"/>: each trigger names the ones it reads, and a rule sets exactly those. A setting its trigger does
/// not read is refused, so a misplaced one is never silently ignored.
/// </para>
/// <para>
/// Rules are evaluated only on a node with the alerts registration (<c>AddAlerts</c>) that holds the store's
/// notification lease, so one node notifies for the whole deployment.
/// </para>
/// </remarks>
public sealed record NotificationRule
{
    /// <summary>The cooldown of a rule that sets none.</summary>
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromMinutes(10);

    /// <summary>The longest window, tolerance and cooldown a rule may set.</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromDays(30);

    /// <summary>The longest name, and the longest channel name, a rule may have.</summary>
    public const int MaxNameLength = 200;

    /// <summary>The longest template a rule may have.</summary>
    public const int MaxTemplateLength = 4000;

    /// <summary>
    /// Gets the rule's name, its identity: unique among the rules, compared ignoring case as configuration keys are.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>Gets what the rule watches.</summary>
    public required NotificationTrigger Trigger { get; init; }

    /// <summary>Gets the name of the channel the rule notifies.</summary>
    public required string Channel { get; init; }

    /// <summary>
    /// Gets the number the trigger compares with: the attempt number for <see cref="NotificationTrigger.RepeatedFailures"/>,
    /// the failure rate for <see cref="NotificationTrigger.FailureRate"/> and the depth for
    /// <see cref="NotificationTrigger.QueueDepth"/>; null for the other triggers.
    /// </summary>
    public double? Threshold { get; init; }

    /// <summary>Gets the span the failure rate is computed over, for <see cref="NotificationTrigger.FailureRate"/>; null for the other triggers.</summary>
    public TimeSpan? Window { get; init; }

    /// <summary>
    /// Gets how late is too late: after an occurrence's due time for <see cref="NotificationTrigger.RecurringLate"/>, at
    /// least zero, and how long jobs may wait on a throttle key for <see cref="NotificationTrigger.ThrottleStarved"/>,
    /// more than zero; null for the other triggers.
    /// </summary>
    public TimeSpan? Tolerance { get; init; }

    /// <summary>Gets the message template, or null for the channel's own message.</summary>
    public string? Template { get; init; }

    /// <summary>
    /// Gets the length of the rule's two cooldowns; <see cref="DefaultCooldown"/> by default. A delivery created Pending
    /// for a subject opens that subject's cooldown, in which later deliveries for it are suppressed as duplicates, and,
    /// when none is open, the rule's cooldown, in which the rule creates at most
    /// <see cref="BellhopOptions.NotificationMaxDeliveriesPerCooldown"/> Pending deliveries, whatever their subjects; the
    /// rest are suppressed by the cap and listed in one digest when it ends. A cooldown stays open while a delivery
    /// created Pending in it is still pending.
    /// </summary>
    public TimeSpan Cooldown { get; init; } = DefaultCooldown;

    /// <summary>Compares rule names: ignoring case, as configuration keys are.</summary>
    internal static StringComparer NameComparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// What is wrong with the rule, as the end of a sentence that starts with its name; null when it is valid. It never
    /// quotes a value, so control characters cannot reach a log line or an exception message.
    /// </summary>
    internal string? FindProblem()
    {
        if (Name is null)
        {
            return "has no name: set it to the rule's name, unique among the rules.";
        }

        if (NewJob.FindIdentifierProblem(Name, MaxNameLength) is { } nameProblem)
        {
            return $"has a name no store can keep: {nameProblem}";
        }

        if (!Enum.IsDefined(Trigger))
        {
            return $"has the trigger {(int)Trigger}, which is not one of {string.Join(", ", Enum.GetNames<NotificationTrigger>())}.";
        }

        if (Channel is null)
        {
            return "has no channel: set it to the name of the channel to notify.";
        }

        if (NewJob.FindIdentifierProblem(Channel, MaxNameLength) is { } channelProblem)
        {
            return $"has a channel name no store can keep: {channelProblem}";
        }

        if (Template is not null && StoreText.FindProblem(Template, MaxTemplateLength, allowBlank: false) is { } templateProblem)
        {
            return $"has a template no store can keep: {templateProblem}";
        }

        if (Cooldown <= TimeSpan.Zero || Cooldown > MaxDuration)
        {
            return $"has the cooldown {Text(Cooldown)}; it must be more than zero and at most {Text(MaxDuration)}.";
        }

        return FindTriggerProblem();
    }

    private string? FindTriggerProblem()
    {
        var (threshold, window, tolerance) = Trigger switch
        {
            NotificationTrigger.RepeatedFailures or NotificationTrigger.QueueDepth => (true, false, false),
            NotificationTrigger.FailureRate => (true, true, false),
            NotificationTrigger.RecurringLate or NotificationTrigger.ThrottleStarved => (false, false, true),
            _ => (false, false, false),
        };

        return FindSettingProblem(nameof(Threshold), Threshold, threshold)
            ?? FindSettingProblem(nameof(Window), Window, window)
            ?? FindSettingProblem(nameof(Tolerance), Tolerance, tolerance)
            ?? (Trigger switch
            {
                NotificationTrigger.RepeatedFailures when !IsWholeNumber(Threshold!.Value, 1) =>
                    $"has the threshold {Text(Threshold!.Value)}; for {Trigger} it is the attempt number, a whole number of at least 1.",
                NotificationTrigger.QueueDepth when !IsWholeNumber(Threshold!.Value, 0) =>
                    $"has the threshold {Text(Threshold!.Value)}; for {Trigger} it is the queue depth, a whole number of at least 0.",
                NotificationTrigger.FailureRate when Threshold is not (>= 0 and < 1) =>
                    $"has the threshold {Text(Threshold!.Value)}; for {Trigger} it is the failure rate, a fraction from 0 up to, not including, 1.",
                NotificationTrigger.FailureRate when Window <= TimeSpan.Zero || Window > MaxDuration =>
                    $"has the window {Text(Window!.Value)}; it must be more than zero and at most {Text(MaxDuration)}.",
                NotificationTrigger.RecurringLate when Tolerance < TimeSpan.Zero || Tolerance > MaxDuration =>
                    $"has the tolerance {Text(Tolerance!.Value)}; for {Trigger} it must be at least zero and at most {Text(MaxDuration)}.",
                NotificationTrigger.ThrottleStarved when Tolerance <= TimeSpan.Zero || Tolerance > MaxDuration =>
                    $"has the tolerance {Text(Tolerance!.Value)}; for {Trigger} it must be more than zero and at most {Text(MaxDuration)}.",
                _ => null,
            });
    }

    private string? FindSettingProblem<T>(string setting, T? value, bool read)
        where T : struct =>
        (read, value.HasValue) switch
        {
            (true, false) => $"has no {setting.ToLowerInvariant()}, which the trigger {Trigger} reads: set it.",
            (false, true) => $"has a {setting.ToLowerInvariant()}, which the trigger {Trigger} does not read: leave it out.",
            _ => null,
        };

    private static string Text(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Text(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

    private static bool IsWholeNumber(double value, int least) =>
        double.IsFinite(value) && value == Math.Floor(value) && value >= least && value <= int.MaxValue;
}

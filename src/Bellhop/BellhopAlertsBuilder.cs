using Bellhop.Hosting;
using Bellhop.Notifications;

namespace Bellhop;

/// <summary>
/// Configures the alerts registration inside <c>AddAlerts</c>: the notification rules defined in code. Rules are also
/// read from configuration section <c>Bellhop:Notifications:Rules</c>; a rule of the same name in code replaces the
/// configuration's as a whole.
/// </summary>
/// <remarks>Not thread-safe; configure Bellhop while services are being registered.</remarks>
public sealed class BellhopAlertsBuilder
{
    private readonly BellhopRegistration _registration;

    internal BellhopAlertsBuilder(BellhopRegistration registration) => _registration = registration;

    /// <summary>Defines a notification rule in code.</summary>
    /// <param name="rule">The rule.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="rule"/> is null.</exception>
    /// <exception cref="ArgumentException">The rule is not valid; the message says what is wrong.</exception>
    /// <exception cref="InvalidOperationException">A rule with the same name, ignoring case, is already defined in code.</exception>
    public BellhopAlertsBuilder AddRule(NotificationRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.FindProblem() is { } problem)
        {
            throw new ArgumentException($"The notification rule {ConfigurationText.Quote(rule.Name ?? string.Empty)} {problem}", nameof(rule));
        }

        if (_registration.NotificationRules.Exists(r => NotificationRule.NameComparer.Equals(r.Name, rule.Name)))
        {
            throw new InvalidOperationException(
                $"AddRule was called twice for the notification rule {ConfigurationText.Quote(rule.Name)}; rule names are unique, ignoring case, so define it once.");
        }

        _registration.NotificationRules.Add(rule);
        return this;
    }
}

namespace Bellhop.Notifications;

/// <summary>
/// One rule as the notification lease holder publishes it to the store, for the Notifications page: the definition it
/// evaluates and where that came from.
/// </summary>
/// <param name="Rule">The definition the holder evaluates.</param>
/// <param name="Origin">Where the definition came from.</param>
/// <param name="OverridesConfiguration">
/// Whether configuration also defines a rule of this name, which the code's definition replaced as a whole; false for a
/// rule of configuration.
/// </param>
public sealed record PublishedNotificationRule(NotificationRule Rule, NotificationRuleOrigin Origin, bool OverridesConfiguration)
{
    /// <summary>Checks the rules a store is asked to publish, as every store does before it writes.</summary>
    /// <exception cref="ArgumentNullException">The list, a rule or its definition is null.</exception>
    /// <exception cref="ArgumentException">A definition is not valid, an origin is not defined, or two rules share a name, ignoring case.</exception>
    internal static void ValidateAll(IReadOnlyList<PublishedNotificationRule> rules, string paramName)
    {
        ArgumentNullException.ThrowIfNull(rules, paramName);
        var names = new HashSet<string>(NotificationRule.NameComparer);
        foreach (var published in rules)
        {
            ArgumentNullException.ThrowIfNull(published, paramName);
            ArgumentNullException.ThrowIfNull(published.Rule, paramName);
            if (published.Rule.FindProblem() is { } problem)
            {
                throw new ArgumentException($"A published rule is not valid: it {problem}", paramName);
            }

            if (!Enum.IsDefined(published.Origin))
            {
                throw new ArgumentException($"A published rule has the origin {(int)published.Origin}, which is not defined.", paramName);
            }

            if (!names.Add(published.Rule.Name))
            {
                throw new ArgumentException("Two published rules share a name; rule names are unique, ignoring case.", paramName);
            }
        }
    }
}

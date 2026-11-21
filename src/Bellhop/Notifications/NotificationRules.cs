using Bellhop.Hosting;
using Bellhop.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Notifications;

/// <summary>
/// The notification rules an alerts node evaluates: those defined in code with <see cref="BellhopAlertsBuilder.AddRule"/>
/// and those of configuration section <c>Bellhop:Notifications:Rules</c>, read through IOptionsMonitor. A rule defined in
/// both is the code's, as a whole. Built on first use, which the node's start makes, so a configured rule that is not
/// valid fails the start before the store is touched.
/// </summary>
/// <remarks>
/// A reload of the configuration is only noted when it happens; the alerts duty's loop takes it (<see cref="Refresh"/>)
/// and applies it as a whole, or not at all: with any configured rule not valid, every rule stays as it was, which is
/// logged, and the reload is tried again at each later call until the configuration is corrected. Only that loop calls
/// <see cref="Refresh"/>.
/// </remarks>
internal sealed class NotificationRules : IDisposable
{
    private readonly IReadOnlyList<NotificationRule> _code;
    private readonly IOptionsMonitor<NotificationRulesConfiguration> _configuration;
    private readonly ILogger<NotificationRules> _logger;
    private readonly IDisposable? _subscription;
    private readonly Lazy<IReadOnlyList<PublishedNotificationRule>> _atStart;
    private IReadOnlyList<PublishedNotificationRule>? _reloaded;
    private int _changes;
    private int _settled;
    private string? _lastRefusal;

    public NotificationRules(
        BellhopRegistration registration, ILogger<NotificationRules> logger, IOptionsMonitor<NotificationRulesConfiguration> configuration)
    {
        _code = [.. registration.NotificationRules];
        _configuration = configuration;
        _logger = logger;
        _subscription = configuration.OnChange((_, _) => Interlocked.Increment(ref _changes));
        _atStart = new Lazy<IReadOnlyList<PublishedNotificationRule>>(BuildAtStart);
    }

    /// <summary>The rules, in ordinal order of their names.</summary>
    /// <exception cref="InvalidOperationException">At first use: a configured rule is not valid; the message names each one and its problem.</exception>
    public IReadOnlyList<PublishedNotificationRule> Current => Volatile.Read(ref _reloaded) ?? _atStart.Value;

    /// <summary>
    /// Applies a reload of the configuration since the last one applied, when its rules are all valid, and logs what it
    /// changed; logs the problems of one that is not, once until they change.
    /// </summary>
    /// <exception cref="InvalidOperationException">The rules at start are not valid, which already failed the start.</exception>
    public void Refresh()
    {
        var current = Current;
        var changes = Volatile.Read(ref _changes);
        if (changes == _settled)
        {
            return;
        }

        var problems = new List<string>();
        var rules = Build(_configuration.CurrentValue, problems);
        if (problems.Count > 0)
        {
            var refusal = string.Join(" ", problems);
            if (!string.Equals(refusal, _lastRefusal, StringComparison.Ordinal))
            {
                _lastRefusal = refusal;
                BellhopLog.NotificationRulesRefused(_logger, refusal);
            }

            return;
        }

        _settled = changes;
        _lastRefusal = null;
        if (rules.SequenceEqual(current))
        {
            // A reload of other configuration, or one that rewrote the same rules.
            return;
        }

        Volatile.Write(ref _reloaded, rules);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var before = current.ToDictionary(r => r.Rule.Name, NotificationRule.NameComparer);
            var after = rules.ToDictionary(r => r.Rule.Name, NotificationRule.NameComparer);
            var added = List(after.Keys.Where(name => !before.ContainsKey(name)));
            var changed = List(after.Where(r => before.TryGetValue(r.Key, out var was) && was != r.Value).Select(r => r.Key));
            var removed = List(before.Keys.Where(name => !after.ContainsKey(name)));
            BellhopLog.NotificationRulesApplied(_logger, added, changed, removed);
        }
    }

    public void Dispose() => _subscription?.Dispose();

    private static string List(IEnumerable<string> names)
    {
        var listed = string.Join(", ", names.Order(StringComparer.Ordinal).Select(ConfigurationText.Quote));
        return listed.Length == 0 ? "none" : listed;
    }

    private List<PublishedNotificationRule> BuildAtStart()
    {
        // The change count is read before the configuration, so a reload while this runs is taken again later.
        _settled = Volatile.Read(ref _changes);
        var problems = new List<string>();
        var rules = Build(_configuration.CurrentValue, problems);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Bellhop's notification rules are not defined correctly: {string.Join(" ", problems)}");
        }

        return rules;
    }

    private List<PublishedNotificationRule> Build(NotificationRulesConfiguration configuration, List<string> problems)
    {
        var configured = new HashSet<string>(NotificationRule.NameComparer);
        var rules = new Dictionary<string, PublishedNotificationRule>(NotificationRule.NameComparer);
        foreach (var entry in configuration.Entries)
        {
            if (!ConfiguredNotificationRuleReader.TryBuild(entry, out var rule, out var problem))
            {
                problems.Add(problem);
                continue;
            }

            // Configuration keys ignore case, so two entries never share a name.
            configured.Add(rule.Name);
            rules[rule.Name] = new PublishedNotificationRule(rule, NotificationRuleOrigin.Configuration, OverridesConfiguration: false);
        }

        // The code's definition replaces the configuration's as a whole, the same precedence as options.
        foreach (var rule in _code)
        {
            rules[rule.Name] = new PublishedNotificationRule(rule, NotificationRuleOrigin.Code, configured.Contains(rule.Name));
        }

        return [.. rules.Values.OrderBy(r => r.Rule.Name, StringComparer.Ordinal)];
    }
}

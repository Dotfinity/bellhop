using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Fires a notification rule for the subjects a test names, by evaluating a rule that watches missed runs: a miss's subject
/// is its recurring job's name, and one job can miss any number of times.
/// </summary>
internal static class RuleFirings
{
    // A store may show an evaluation a committed miss a moment later. Each try is a call to the store, which paces them.
    private const int _maxTries = 10_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Starts a new version of the rule, so it fires only for the misses recorded from now on, and returns the evaluation
    /// that fires it, for at most <paramref name="maxFirings"/> of them a call.
    /// </summary>
    public static async Task<NotificationEvaluation> StartAsync(
        IJobStore store, string leaseToken, string rule, int cap, int maxFirings = 1, TimeSpan? cooldown = null)
    {
        // The tolerance is part of a version's identity and decides nothing for a job that is never late, so it numbers the versions.
        var latest = await store.GetLatestNotificationDeliveriesAsync(null, 1, Ct);
        var evaluation = new NotificationEvaluation
        {
            Rule = new NotificationRule
            {
                Name = rule,
                Trigger = NotificationTrigger.RecurringLate,
                Channel = "ops",
                Cooldown = cooldown ?? TimeSpan.FromMinutes(10),
                Tolerance = TimeSpan.FromMilliseconds(latest.Count == 0 ? 0 : latest[0].Id),
            },
            MaxDeliveriesPerCooldown = cap,
            NodeLostAfter = TimeSpan.FromMinutes(5),
            MaxFirings = maxFirings,
        };
        var started = await store.EvaluateNotificationRuleAsync(leaseToken, evaluation, Ct);
        started.Should().NotBeNull("the token holds the lease");
        (started!.Started, started.Deliveries.Count).Should().Be((true, 0), "the version is new, so it fires for nothing yet");
        return evaluation;
    }

    /// <summary>Records one missed run for each subject, in order, of a recurring job of that name that is due in years, so never late.</summary>
    public static async Task MissAsync(IJobStore store, params IReadOnlyList<string> subjects)
    {
        foreach (var subject in subjects)
        {
            var read = await store.GetRecurringJobAsync(subject, Ct)
                ?? await EvaluationStore.AddRecurringAsync(store, EvaluationStore.Recurring(subject, (await EvaluationStore.NextHourAsync(store)).AddDays(3650)));
            var due = read.NextRunAt!.Value;
            var missed = new MissedInstants(due, due, 1, 1, RecurringMissDropReason.ScheduleChange);
            await EvaluationStore.WriteAsync(store, new RecurringJobWrite(read, read with { NextRunAt = due.AddHours(1) }, missed: missed));
        }
    }

    /// <summary>Evaluates until the rule fires; null when the token does not hold the lease.</summary>
    public static async Task<IReadOnlyList<NotificationDelivery>?> EvaluateAsync(IJobStore store, string leaseToken, NotificationEvaluation evaluation)
    {
        for (var i = 0; i < _maxTries; i++)
        {
            var result = await store.EvaluateNotificationRuleAsync(leaseToken, evaluation, Ct);
            if (result is null || result.Deliveries.Count > 0)
            {
                return result?.Deliveries;
            }
        }

        throw new InvalidOperationException($"The rule {evaluation.Rule.Name} did not fire, though a miss was recorded for it.");
    }

    /// <summary>Fires the rule once for each subject, in order, and returns the deliveries. The token must hold the lease.</summary>
    public static async Task<IReadOnlyList<NotificationDelivery>> FireAllAsync(
        IJobStore store, string leaseToken, string rule, int cap, IReadOnlyList<string> subjects, TimeSpan? cooldown = null)
    {
        var evaluation = await StartAsync(store, leaseToken, rule, cap, NotificationEvaluation.MaxFiringsLimit, cooldown);
        await MissAsync(store, subjects);
        var created = new List<NotificationDelivery>();
        while (created.Count < subjects.Count)
        {
            created.AddRange((await EvaluateAsync(store, leaseToken, evaluation))!);
        }

        created.Select(d => (d.Rule, d.Subject, d.IsTest, d.IsDigest, d.Attempts)).Should().Equal(subjects.Select(s => (rule, s, false, false, 0)));
        return created;
    }

    /// <summary>Fires the rule once for the subject and returns the delivery. The token must hold the lease.</summary>
    public static async Task<NotificationDelivery> FireAsync(
        IJobStore store, string leaseToken, string subject, string rule = "dead-letters", int cap = 1000, TimeSpan? cooldown = null) =>
        (await FireAllAsync(store, leaseToken, rule, cap, [subject], cooldown))[0];
}

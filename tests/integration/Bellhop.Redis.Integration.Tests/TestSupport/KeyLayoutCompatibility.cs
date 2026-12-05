namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The Redis store's layout check in the release gate: whether the build's key layout (docs/redis-key-layout.md) is
/// compatible with the release baseline's, so nodes of the baseline keep working on the data the build's nodes write.
/// </summary>
/// <remarks>
/// <para>Within a major version the build may only add keys, job-hash fields and channels:</para>
/// <list type="bullet">
/// <item>every key pattern of the baseline stays, written as it was, with the same Redis type;</item>
/// <item>every field of the baseline's job hash stays;</item>
/// <item>every channel of the baseline stays, in the store's channel table or the Redis notifications' one;</item>
/// <item>the layout version may not fall. It may rise, as a migration of the stored data, only with a row in "Migrating by
/// hand" for each version above the baseline's, so operators who migrate by hand can follow.</item>
/// </list>
/// <para>
/// Not compared, so a change to them is for review: what a key holds and who writes it (the Score or value and Written by
/// columns), and what a field or a channel carries; the fields of every hash but the job hash, such as the recurring job,
/// notification, dashboard API key, node sample, store, generation, reset and throttle hashes, which the document
/// describes in prose rather than a table; and the packed forms of history entries and captured log lines.
/// </para>
/// </remarks>
internal static class KeyLayoutCompatibility
{
    /// <summary>Every way the build's layout breaks the baseline's, one readable line each; empty when the build only adds.</summary>
    public static IReadOnlyList<string> Violations(KeyLayout baseline, KeyLayout build)
    {
        var violations = new List<string>();
        if (build.Version < baseline.Version)
        {
            violations.Add($"lowers the layout version from {baseline.Version} to {build.Version}");
        }

        for (var version = baseline.Version + 1; version <= build.Version; version++)
        {
            if (!build.MigrationVersions.Contains(version))
            {
                violations.Add($"raises the layout version to {build.Version} without a row for version {version} under Migrating by hand");
            }
        }

        var patterns = build.Patterns.ToDictionary(p => p.Pattern, StringComparer.Ordinal);
        foreach (var old in baseline.Patterns)
        {
            if (!patterns.TryGetValue(old.Pattern, out var now))
            {
                violations.Add($"removes key {old.Pattern}");
            }
            else if (now.Type != old.Type)
            {
                violations.Add($"changes the type of key {old.Pattern} from {old.Type} to {now.Type}");
            }
        }

        violations.AddRange(baseline.JobHashFields.Except(build.JobHashFields, StringComparer.Ordinal).Select(f => $"removes job-hash field {f}"));
        violations.AddRange(baseline.Channels.Except(build.Channels, StringComparer.Ordinal).Select(c => $"removes channel {c}"));
        return violations;
    }
}

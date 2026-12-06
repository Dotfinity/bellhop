using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// Test-only triggers in a schema of their own that check every claim of a job with a concurrency key, and every start
/// recorded for a rate limit, as the claiming transaction commits, against the settings the store holds at that moment.
/// </summary>
/// <remarks>
/// Both triggers are deferred to commit and take an advisory lock of the audit's own first, so the checks run one after
/// another in commit order, each seeing every claim committed before it: two claims that both passed the store's
/// checks at once, which no single claim's statement can see, are caught by whichever commits second. The store has
/// decided before the trigger runs, so the audit cannot hide such a race. Every start is copied to
/// <c>audit.starts</c>, which nothing prunes. A rate limit's removal forgets the store's starts but not the audit's, so
/// a test that removes one must not read the audit's rate checks.
/// </remarks>
internal static class ThrottleAudit
{
    private const long _keyLock = 7_042_000_001;
    private const long _startLock = 7_042_000_002;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Installs the audit on the migrated default schema.</summary>
    public static Task InstallAsync(TestDatabase db) =>
        db.ExecuteAsync(
            $$"""
            CREATE SCHEMA audit;
            CREATE TABLE audit.key_claims (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, job_id bigint NOT NULL, key text NOT NULL,
                holders bigint NOT NULL, max integer NOT NULL);
            CREATE TABLE audit.starts (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, key text NOT NULL, started_at timestamptz NOT NULL,
                rate_limit integer NOT NULL, window_us bigint NOT NULL, sliding boolean NOT NULL, in_window bigint NOT NULL);

            CREATE FUNCTION audit.check_key() RETURNS trigger LANGUAGE plpgsql AS $$
            DECLARE held bigint; allowed integer;
            BEGIN
                PERFORM pg_advisory_xact_lock({{_keyLock}});
                SELECT count(*) INTO held FROM bellhop.jobs WHERE state = 2 AND concurrency_key = NEW.concurrency_key;
                SELECT coalesce((SELECT concurrency_key_max FROM bellhop.throttles WHERE key = NEW.concurrency_key), 1) INTO allowed;
                INSERT INTO audit.key_claims (job_id, key, holders, max) VALUES (NEW.id, NEW.concurrency_key, held, allowed);
                RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER audit_key_claims AFTER UPDATE OF state ON bellhop.jobs
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                WHEN (NEW.state = 2 AND OLD.state <> 2 AND NEW.concurrency_key IS NOT NULL)
                EXECUTE FUNCTION audit.check_key();

            CREATE FUNCTION audit.check_start() RETURNS trigger LANGUAGE plpgsql AS $$
            DECLARE t record; us bigint; window_start timestamptz; counted bigint;
            BEGIN
                PERFORM pg_advisory_xact_lock({{_startLock}});
                SELECT rate_limit, window_ticks / 10 AS window_us, sliding INTO t FROM bellhop.throttles WHERE key = NEW.key;
                us := round(extract(epoch FROM NEW.started_at) * 1000000)::bigint;
                window_start := CASE WHEN t.sliding
                    THEN NEW.started_at - (t.window_us - 1) * interval '1 microsecond'
                    ELSE timestamptz 'epoch' + (us - us % t.window_us) * interval '1 microsecond' END;
                SELECT count(*) + 1 INTO counted FROM audit.starts WHERE key = NEW.key AND started_at >= window_start;
                INSERT INTO audit.starts (key, started_at, rate_limit, window_us, sliding, in_window)
                VALUES (NEW.key, NEW.started_at, t.rate_limit, t.window_us, t.sliding, counted);
                RETURN NULL;
            END $$;
            CREATE CONSTRAINT TRIGGER audit_starts AFTER INSERT ON bellhop.throttle_starts
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION audit.check_start();
            """);

    /// <summary>Every audited claim of a job with a concurrency key, in commit order.</summary>
    public static async Task<IReadOnlyList<KeyClaim>> KeyClaimsAsync(TestDatabase db)
    {
        var claims = new List<KeyClaim>();
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT job_id, key, holders, max FROM audit.key_claims ORDER BY id", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            claims.Add(new KeyClaim(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt32(3)));
        }

        return claims;
    }

    /// <summary>Every audited start, in commit order.</summary>
    public static async Task<IReadOnlyList<AuditedStart>> StartsAsync(TestDatabase db)
    {
        var starts = new List<AuditedStart>();
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT key, round(extract(epoch FROM started_at) * 1000000)::bigint, rate_limit, window_us, sliding, in_window FROM audit.starts ORDER BY id",
            connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            starts.Add(new AuditedStart(reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetBoolean(4), reader.GetInt64(5)));
        }

        return starts;
    }

    /// <summary>
    /// The fixed windows of <paramref name="windowUs"/> that hold more than <paramref name="limit"/> of the starts, each
    /// as its index since the epoch and the starts in it.
    /// </summary>
    public static IReadOnlyList<(long Window, int Starts)> OverfullFixedWindows(IReadOnlyList<AuditedStart> starts, long windowUs, int limit) =>
        [.. starts.GroupBy(s => s.StartedAtUs / windowUs).Select(g => (g.Key, g.Count())).Where(w => w.Item2 > limit)];

    /// <summary>
    /// The starts at which more than <paramref name="limit"/> starts lie in the sliding window of
    /// <paramref name="windowUs"/> that ends there, each with how many lie in it.
    /// </summary>
    public static IReadOnlyList<(long EndUs, int Starts)> OverfullSlidingWindows(IReadOnlyList<AuditedStart> starts, long windowUs, int limit)
    {
        var times = starts.Select(s => s.StartedAtUs).Order().ToArray();
        var overfull = new List<(long, int)>();
        var first = 0;
        for (var last = 0; last < times.Length; last++)
        {
            while (times[first] <= times[last] - windowUs)
            {
                first++;
            }

            if (last - first + 1 > limit)
            {
                overfull.Add((times[last], last - first + 1));
            }
        }

        return overfull;
    }
}

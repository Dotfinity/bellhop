namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A test-only trigger on the test database's jobs table that counts every row a statement writes and can fail the
/// statement at its k-th row, after the rows before it were written. The count is kept in a sequence, which no
/// rollback undoes, so another session sees how far a statement got even when nothing of it is kept.
/// </summary>
internal static class RowFault
{
    public const string SqlState = "P0001";

    /// <summary>Installs the trigger on the migrated default schema; no statement fails until <see cref="FailAtAsync"/>.</summary>
    public static Task InstallAsync(TestDatabase db) =>
        db.ExecuteAsync(
            """
            CREATE TABLE public.row_fault (fail_at integer);
            INSERT INTO public.row_fault VALUES (NULL);
            CREATE SEQUENCE public.rows_written;
            CREATE FUNCTION public.count_or_fail_row() RETURNS trigger LANGUAGE plpgsql AS $$
            DECLARE
                written integer := coalesce(nullif(current_setting('row_fault.written', true), ''), '0')::integer + 1;
            BEGIN
                PERFORM set_config('row_fault.written', written::text, true);
                PERFORM nextval('public.rows_written');
                IF written = (SELECT fail_at FROM public.row_fault) THEN
                    RAISE EXCEPTION 'injected fault at row % of the statement', written USING ERRCODE = 'P0001';
                END IF;
                RETURN NEW;
            END
            $$;
            CREATE TRIGGER count_or_fail_row BEFORE INSERT ON bellhop.jobs FOR EACH ROW EXECUTE FUNCTION public.count_or_fail_row();
            """);

    /// <summary>Makes every later transaction fail at the row with this number in it, counted from 1; null for no fault.</summary>
    public static Task FailAtAsync(TestDatabase db, int? row) =>
        db.ExecuteAsync(row is { } k ? FormattableString.Invariant($"UPDATE public.row_fault SET fail_at = {k}") : "UPDATE public.row_fault SET fail_at = NULL");

    /// <summary>
    /// How many rows have reached the trigger since it was installed, kept or not: every row a statement wrote, and the
    /// row it failed at, which was not written.
    /// </summary>
    public static async Task<long> RowsReachedAsync(TestDatabase db) =>
        await db.ScalarAsync<bool>("SELECT is_called FROM public.rows_written")
            ? await db.ScalarAsync<long>("SELECT last_value FROM public.rows_written")
            : 0;
}

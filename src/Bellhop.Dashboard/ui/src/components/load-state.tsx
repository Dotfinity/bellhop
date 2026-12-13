interface LoadStateProps {
  // Why the last read failed; shown while it stays failed, over data from an earlier read too.
  error: Error | null;
  // True only while there is no data yet to show.
  loading: boolean;
  errorTestId: string;
}

export function LoadState({ error, loading, errorTestId }: LoadStateProps) {
  return (
    <>
      {error && (
        <p role="status" data-testid={errorTestId} className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
          {error.message}
        </p>
      )}
      {loading && (
        <p role="status" className="text-sm text-muted-foreground">
          Loading…
        </p>
      )}
    </>
  );
}

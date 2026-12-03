import { useEffect, useRef, useState } from "react";
import { ApiError, type Overview } from "@/lib/api";
import { pollIntervalMs } from "@/lib/live";

// What a page shows changes when jobs change state, which the live overview's counts reflect. Node heartbeats are
// left out, so a page is not read again on every heartbeat while nothing else moves.
export function refreshKey(overview: Overview | null): string {
  return overview === null ? "" : JSON.stringify([overview.counts, overview.recent]);
}

// Follows key, changing at most once every intervalMs, for a page whose read costs too much to make at every change
// the overview shows. A change is taken in at once when the last was intervalMs ago or more, else when the interval
// ends, the latest one only. The overview's first arrival, from the empty key, is taken in at once and starts no
// interval, as the page has only just been read.
export function useThrottledKey(key: string, intervalMs: number): string {
  const [shown, setShown] = useState(key);
  const changed = useRef(Number.NEGATIVE_INFINITY);

  useEffect(() => {
    if (key === shown) {
      return;
    }

    const first = shown === "";
    const timer = window.setTimeout(
      () => {
        if (!first) {
          changed.current = Date.now();
        }

        setShown(key);
      },
      first ? 0 : Math.max(0, changed.current + intervalMs - Date.now()),
    );
    return () => window.clearTimeout(timer);
  }, [key, shown, intervalMs]);

  return shown;
}

export interface Refreshed<T> {
  // The last data read for this URL, kept while a later read runs or fails.
  data: T | null;
  error: Error | null;
  loading: boolean;
}

interface Loaded<T> extends Refreshed<T> {
  url: string | null;
}

// A refused query or an unknown job stays so until the URL changes; anything else may pass, so it is read again.
function isRetried(error: Error): boolean {
  return !(error instanceof ApiError && (error.status === 400 || error.status === 404));
}

// Reads url, and again each time key changes. A read that is running is not aborted for a new key, so a store that
// changes faster than it answers still gets its answers shown; the next read starts when it ends. Reads are aborted
// when the URL changes or the page goes, and their answers dropped.
export function useRefreshed<T>(
  url: string | null,
  load: (url: string, signal: AbortSignal) => Promise<T>,
  key: string,
): Refreshed<T> {
  const [state, setState] = useState<Loaded<T>>({ url, data: null, error: null, loading: url !== null });
  const wantedKey = useRef(key);
  const wake = useRef<(() => void) | null>(null);

  useEffect(() => {
    if (url === null) {
      return;
    }

    const aborts = new AbortController();
    let running = false;
    let readKey: string | null = null;
    let retryTimer: number | undefined;

    const run = async () => {
      running = true;
      window.clearTimeout(retryTimer);
      while (!aborts.signal.aborted && readKey !== wantedKey.current) {
        readKey = wantedKey.current;
        setState((s) => (s.url === url ? { ...s, loading: true } : { url, data: null, error: null, loading: true }));
        try {
          const data = await load(url, aborts.signal);
          if (!aborts.signal.aborted) {
            setState({ url, data, error: null, loading: false });
          }
        } catch (caught) {
          if (aborts.signal.aborted) {
            break;
          }

          const error = caught instanceof Error ? caught : new Error(String(caught));
          setState((s) => ({ url, data: s.url === url ? s.data : null, error, loading: false }));
          if (isRetried(error)) {
            retryTimer = window.setTimeout(() => {
              readKey = null;
              wake.current?.();
            }, pollIntervalMs);
          }
        }
      }

      running = false;
    };

    wake.current = () => {
      if (!running) {
        void run();
      }
    };
    void run();

    return () => {
      aborts.abort();
      window.clearTimeout(retryTimer);
      wake.current = null;
    };
  }, [url, load]);

  useEffect(() => {
    wantedKey.current = key;
    wake.current?.();
  }, [key]);

  // Until the effect has started the new URL's read, the state still holds the old URL's data.
  return state.url === url ? state : { data: null, error: null, loading: url !== null };
}

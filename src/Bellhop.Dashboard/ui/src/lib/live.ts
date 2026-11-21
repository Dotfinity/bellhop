import { useEffect, useState } from "react";
import { eventsUrl, fetchOverview, type Overview } from "@/lib/api";

// How the page gets its updates: a Server-Sent Events stream, or polling the JSON API where the browser has
// no EventSource, the stream request fails, or a proxy buffers it so nothing arrives.
export type Transport = "connecting" | "stream" | "polling";

export const pollIntervalMs = 2000;

// The server sends the overview as soon as a stream opens, so a stream with nothing in it this long is buffered.
export const firstEventTimeoutMs = 10000;

export interface LiveOverview {
  overview: Overview | null;
  transport: Transport;
  error: string | null;
}

export function useLiveOverview(): LiveOverview {
  const [state, setState] = useState<LiveOverview>({ overview: null, transport: "connecting", error: null });

  useEffect(() => {
    let stopped = false;
    let source: EventSource | null = null;
    let polling = false;
    let pollTimer: number | undefined;
    let firstEventTimer: number | undefined;
    const aborts = new AbortController();

    const poll = async () => {
      try {
        const overview = await fetchOverview(aborts.signal);
        if (!stopped) {
          setState({ overview, transport: "polling", error: null });
        }
      } catch (error) {
        if (!stopped && !aborts.signal.aborted) {
          setState((s) => ({ ...s, transport: "polling", error: error instanceof Error ? error.message : String(error) }));
        }
      } finally {
        if (!stopped) {
          pollTimer = window.setTimeout(poll, pollIntervalMs);
        }
      }
    };

    const fallBack = () => {
      window.clearTimeout(firstEventTimer);
      if (source) {
        source.close();
        source = null;
      }

      if (!stopped && !polling) {
        polling = true;
        setState((s) => ({ ...s, transport: "polling" }));
        void poll();
      }
    };

    if (typeof window.EventSource !== "function") {
      fallBack();
    } else {
      let received = false;
      source = new EventSource(eventsUrl);
      firstEventTimer = window.setTimeout(fallBack, firstEventTimeoutMs);
      source.addEventListener("overview", (event) => {
        window.clearTimeout(firstEventTimer);
        received = true;
        try {
          const overview = JSON.parse((event as MessageEvent<string>).data) as Overview;
          setState({ overview, transport: "stream", error: null });
        } catch {
          fallBack();
        }
      });
      // The server ends every stream after a few minutes, so access is checked again, and EventSource reconnects. A
      // stream that never worked, a reconnect the server refuses, or one that brings nothing in time means streams do
      // not work here (a proxy that refuses or buffers them), and polling keeps the page live instead.
      source.addEventListener("error", () => {
        if (!received || source?.readyState === EventSource.CLOSED) {
          fallBack();
          return;
        }

        received = false;
        window.clearTimeout(firstEventTimer);
        firstEventTimer = window.setTimeout(fallBack, firstEventTimeoutMs);
      });
    }

    return () => {
      stopped = true;
      aborts.abort();
      window.clearTimeout(pollTimer);
      window.clearTimeout(firstEventTimer);
      source?.close();
    };
  }, []);

  return state;
}

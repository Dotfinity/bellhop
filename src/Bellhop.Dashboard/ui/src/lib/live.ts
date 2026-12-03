import { useEffect, useState } from "react";
import { eventsUrl, fetchOverview, type Overview } from "@/lib/api";

// How the page gets its updates: a Server-Sent Events stream, or polling the JSON API where the browser has
// no EventSource, the stream request fails, or a proxy buffers it so nothing arrives.
export type Transport = "connecting" | "stream" | "polling";

export const pollIntervalMs = 2000;

// The server sends a stream's first event as soon as it opens, so a stream with nothing in it this long is buffered.
export const firstEventTimeoutMs = 10000;

// What a live page reads: a stream and its events, and the JSON API read that replaces it when streams do not work.
export interface LiveFeed<T> {
  streamUrl: string;
  // Each event the page takes, by name, given its data. One that throws, on data it cannot use, makes the page poll.
  events: Record<string, (data: string) => void>;
  // One read while polling, and what the page does with its answer, or with its failure, which says whether to read
  // again. Neither is called once the feed is closed.
  read: (signal: AbortSignal) => Promise<T>;
  polled: (data: T) => void;
  pollFailed: (error: Error) => boolean;
  // The page starts polling, and keeps what it shows until the first read answers.
  polling?: () => void;
  // How long to wait between reads while polling; pollIntervalMs unless the feed's data changes no faster than that.
  pollDelayMs?: () => number;
}

// Opens the feed's stream, or polls where it does not work; returns what closes it.
export function openLiveFeed<T>(feed: LiveFeed<T>): () => void {
  let stopped = false;
  let source: EventSource | null = null;
  let polling = false;
  let pollTimer: number | undefined;
  let firstEventTimer: number | undefined;
  const aborts = new AbortController();

  const poll = async () => {
    let again = true;
    try {
      const data = await feed.read(aborts.signal);
      if (!stopped) {
        feed.polled(data);
      }
    } catch (error) {
      if (!stopped && !aborts.signal.aborted) {
        again = feed.pollFailed(error instanceof Error ? error : new Error(String(error)));
      }
    } finally {
      if (!stopped && again) {
        pollTimer = window.setTimeout(poll, feed.pollDelayMs?.() ?? pollIntervalMs);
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
      feed.polling?.();
      void poll();
    }
  };

  if (typeof window.EventSource !== "function") {
    fallBack();
  } else {
    let received = false;
    source = new EventSource(feed.streamUrl);
    firstEventTimer = window.setTimeout(fallBack, firstEventTimeoutMs);
    for (const [name, handle] of Object.entries(feed.events)) {
      source.addEventListener(name, (event) => {
        window.clearTimeout(firstEventTimer);
        received = true;
        try {
          handle((event as MessageEvent<string>).data);
        } catch {
          fallBack();
        }
      });
    }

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
}

export interface LiveOverview {
  overview: Overview | null;
  transport: Transport;
  error: string | null;
}

export function useLiveOverview(): LiveOverview {
  const [state, setState] = useState<LiveOverview>({ overview: null, transport: "connecting", error: null });

  useEffect(
    () =>
      openLiveFeed({
        streamUrl: eventsUrl,
        events: {
          overview: (data) => {
            const overview = JSON.parse(data) as Overview;
            setState({ overview, transport: "stream", error: null });
          },
        },
        read: fetchOverview,
        polled: (overview) => setState({ overview, transport: "polling", error: null }),
        pollFailed: (error) => {
          setState((s) => ({ ...s, transport: "polling", error: error.message }));
          return true;
        },
        polling: () => setState((s) => ({ ...s, transport: "polling" })),
      }),
    [],
  );

  return state;
}

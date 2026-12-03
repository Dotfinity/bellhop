import { useEffect, useState } from "react";
import { fetchNodes, nodeEventsUrl, type NodeList } from "@/lib/api";
import { openLiveFeed, pollIntervalMs } from "@/lib/live";

export interface LiveNodes {
  // The nodes as last read, kept while a later read fails.
  nodes: NodeList | null;
  error: Error | null;
  loading: boolean;
}

// The nodes, kept live while their page is open: over their stream, which sends them once per sample interval, or by
// reading them that often where streams do not work, since samples change no faster.
export function useLiveNodes(): LiveNodes {
  const [state, setState] = useState<LiveNodes>({ nodes: null, error: null, loading: true });

  useEffect(() => {
    let intervalMs = pollIntervalMs;
    const show = (nodes: NodeList) => {
      intervalMs = Math.max(pollIntervalMs, nodes.sampleIntervalSeconds * 1000);
      setState({ nodes, error: null, loading: false });
    };

    return openLiveFeed({
      streamUrl: nodeEventsUrl,
      events: {
        nodes: (data) => show(JSON.parse(data) as NodeList),
      },
      read: fetchNodes,
      polled: show,
      pollFailed: (error) => {
        setState((s) => ({ ...s, error, loading: false }));
        return true;
      },
      pollDelayMs: () => intervalMs,
    });
  }, []);

  return state;
}

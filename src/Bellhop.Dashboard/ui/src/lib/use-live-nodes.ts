import { useEffect, useState } from "react";
import { fetchNodes, nodeEventsUrl, nodesUrl, type NodeList } from "@/lib/api";
import { openLiveFeed, pollIntervalMs } from "@/lib/live";

export interface LiveNodes {
  // The nodes as last read, kept while a later read fails.
  nodes: NodeList | null;
  error: Error | null;
  loading: boolean;
}

// A page of the nodes, kept live while their page is open: over their stream, which sends the page once per sample
// interval, or by reading it that often where streams do not work, since samples change no faster.
export function useLiveNodes(after: string | undefined): LiveNodes {
  const [state, setState] = useState<LiveNodes>({ nodes: null, error: null, loading: true });

  useEffect(() => {
    let intervalMs = pollIntervalMs;
    const show = (nodes: NodeList) => {
      intervalMs = Math.max(pollIntervalMs, nodes.sampleIntervalSeconds * 1000);
      setState({ nodes, error: null, loading: false });
    };

    return openLiveFeed({
      streamUrl: nodeEventsUrl(after),
      events: {
        nodes: (data) => show(JSON.parse(data) as NodeList),
      },
      read: (signal) => fetchNodes(nodesUrl(after), signal),
      polled: show,
      pollFailed: (error) => {
        setState((s) => ({ ...s, error, loading: false }));
        return true;
      },
      pollDelayMs: () => intervalMs,
    });
  }, [after]);

  return state;
}

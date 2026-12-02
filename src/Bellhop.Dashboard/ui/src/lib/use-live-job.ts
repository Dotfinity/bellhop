import { useEffect, useState } from "react";
import {
  ApiError,
  fetchJob,
  jobEventsUrl,
  jobUrl,
  type JobDetail,
  type JobLog,
  type JobLogUpdate,
  type JobStreamDetail,
} from "@/lib/api";
import { openLiveFeed } from "@/lib/live";

export interface LiveJob {
  // The job as last read, kept while a later read fails.
  job: JobDetail | null;
  error: Error | null;
  loading: boolean;
}

const noLog: JobLog = { lines: [], truncated: false };

// One job, kept live while its page is open: over its stream, or by reading it every pollIntervalMs where streams do
// not work. A job that is not stored stops the reads, as it does not come back.
export function useLiveJob(id: string | null): LiveJob {
  const [state, setState] = useState<LiveJob>({ job: null, error: null, loading: id !== null });

  useEffect(() => {
    if (id === null) {
      return;
    }

    let detail: JobStreamDetail | null = null;
    let log: JobLog | null = null;
    const show = () => {
      if (detail !== null) {
        setState({ job: { ...detail, log: log ?? noLog }, error: null, loading: false });
      }
    };

    return openLiveFeed({
      streamUrl: jobEventsUrl(id),
      events: {
        job: (data) => {
          detail = JSON.parse(data) as JobStreamDetail;
          show();
        },
        // Lines from 0 replace the page's; any other start must follow its last line, or the page has missed some.
        log: (data) => {
          const update = JSON.parse(data) as JobLogUpdate;
          const shown = log?.lines ?? [];
          if (update.from !== 0 && update.from !== shown.length) {
            throw new Error(`The log event starts at line ${update.from}, but the page has ${shown.length}.`);
          }

          log = { lines: update.from === 0 ? update.lines : [...shown, ...update.lines], truncated: update.truncated };
          show();
        },
      },
      read: (signal) => fetchJob(jobUrl(id), signal),
      polled: (job) => setState({ job, error: null, loading: false }),
      pollFailed: (error) => {
        setState((s) => ({ ...s, error, loading: false }));
        return !(error instanceof ApiError && error.status === 404);
      },
    });
  }, [id]);

  return state;
}

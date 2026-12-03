import { useEffect, useState } from "react";
import { ApiError, fetchSchedulePreview, schedulePreviewUrl, type SchedulePreview, type TimeMode } from "@/lib/api";

// How long the form stays unchanged before its schedule is previewed, so typing sends one request, not one a key.
export const previewDelayMs = 300;

export interface SchedulePreviewState {
  // The preview of what the form held when it was last read; kept while a newer read runs.
  preview: SchedulePreview | null;
  // Why the server refused what the form holds (a 400's or 404's detail), or why it could not be read.
  problem: string | null;
  // Whether the server refused the schedule, rather than failing to answer.
  refused: boolean;
  // Whether the form changed since what is shown was read.
  pending: boolean;
}

const idle: SchedulePreviewState = { preview: null, problem: null, refused: false, pending: false };

// The next runs of the schedule in a form, read again once the form has not changed for previewDelayMs. A read for
// values the form no longer holds is aborted, so what is shown always follows the form. Nothing is read while the
// schedule is empty.
export function useSchedulePreview(schedule: string, timeMode: TimeMode, timeZone: string | null, name: string | null): SchedulePreviewState {
  const [state, setState] = useState<SchedulePreviewState>(idle);
  const trimmed = schedule.trim();
  const url = trimmed === "" ? null : schedulePreviewUrl(trimmed, timeMode, timeZone, name);

  useEffect(() => {
    if (url === null) {
      setState(idle);
      return;
    }

    setState((s) => ({ ...s, pending: true }));
    const aborts = new AbortController();
    const timer = window.setTimeout(() => {
      fetchSchedulePreview(url, aborts.signal).then(
        (preview) => {
          if (!aborts.signal.aborted) {
            setState({ preview, problem: null, refused: false, pending: false });
          }
        },
        (caught: unknown) => {
          if (aborts.signal.aborted) {
            return;
          }

          const refused = caught instanceof ApiError && (caught.status === 400 || caught.status === 404);
          const problem = caught instanceof Error ? caught.message : String(caught);
          setState({ preview: null, problem, refused, pending: false });
        },
      );
    }, previewDelayMs);

    return () => {
      window.clearTimeout(timer);
      aborts.abort();
    };
  }, [url]);

  return url === null ? idle : state;
}

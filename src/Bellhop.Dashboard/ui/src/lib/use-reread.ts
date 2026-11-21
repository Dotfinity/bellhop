import { useCallback, useState } from "react";

// The page's read key: the live overview's, plus a count of the actions made from the page, so each action's
// result is read back at once rather than with the next change the overview shows.
export function useReread(refresh: string): [string, () => void] {
  const [actions, setActions] = useState(0);
  const reread = useCallback(() => setActions((n) => n + 1), []);
  return [`${refresh}|${actions}`, reread];
}

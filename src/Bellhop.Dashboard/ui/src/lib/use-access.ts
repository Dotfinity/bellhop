import { accessUrl, fetchAccess, type Access } from "@/lib/api";
import { useRefreshed } from "@/lib/refreshed";

// What this session may do, read once per page: null until known, so no action is offered before then.
export function useAccess(): Access | null {
  return useRefreshed(accessUrl, fetchAccess, "").data;
}

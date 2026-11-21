import type { Access } from "@/lib/api";
import { noActionsText } from "@/lib/operate";

export function OperateNote({ access }: { access: Access | null }) {
  const text = noActionsText(access);
  return text === null ? null : (
    <p data-testid="operate-note" className="rounded-md border px-4 py-3 text-sm">
      {text}
    </p>
  );
}

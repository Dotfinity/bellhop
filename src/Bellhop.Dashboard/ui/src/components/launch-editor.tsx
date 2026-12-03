import { useEffect, useRef } from "react";
import type { JsonSchema } from "@/lib/api";

// What the dashboard hands a custom launch editor's mount(element, context), as docs/production.md documents it.
interface EditorContext {
  jobName: string;
  schema: JsonSchema | null;
  value: unknown;
  setValue: (value: unknown) => void;
  disabled: boolean;
}

type Mount = (element: HTMLElement, context: EditorContext) => unknown;

interface LaunchEditorProps {
  // The module's path on the dashboard's origin, as the server gave it: imported exactly so.
  module: string;
  jobName: string;
  schema: JsonSchema | null;
  // The payload the editor last gave, which a remount starts from.
  value: unknown;
  onChange: (value: unknown) => void;
  disabled: boolean;
  onFailed: () => void;
}

// An editor the application registered for a job type, mounted into an element of its own. The page renders nothing
// into that element, so the editor owns it; it is emptied when the editor goes, after the editor's own cleanup.
export function LaunchEditor({ module, jobName, schema, value, onChange, disabled, onFailed }: LaunchEditorProps) {
  const container = useRef<HTMLDivElement>(null);
  const latest = useRef({ value, onChange, onFailed });
  useEffect(() => {
    latest.current = { value, onChange, onFailed };
  });

  useEffect(() => {
    const element = container.current;
    if (element === null) {
      return;
    }

    let gone = false;
    let cleanup: (() => void) | null = null;
    const mount = async () => {
      // The CSP's script-src 'self' lets the page import a module from its own origin only.
      const loaded = (await import(/* @vite-ignore */ module)) as { default?: unknown };
      if (gone) {
        return;
      }

      if (typeof loaded.default !== "function") {
        throw new TypeError("The module has no default export to mount.");
      }

      const returned = (loaded.default as Mount)(element, {
        jobName,
        schema,
        value: latest.current.value,
        setValue: (next: unknown) => {
          if (!gone) {
            latest.current.onChange(next);
          }
        },
        disabled,
      });
      if (typeof returned === "function") {
        cleanup = returned as () => void;
      }
    };

    mount().catch(() => {
      if (!gone) {
        latest.current.onFailed();
      }
    });

    return () => {
      gone = true;
      try {
        cleanup?.();
      } catch {
        // The application's cleanup failing must not take the dashboard down with it; the element is emptied anyway.
      }

      element.replaceChildren();
    };
  }, [module, jobName, schema, disabled]);

  return <div ref={container} data-testid="launch-editor" data-editor={module} className="min-w-0" />;
}

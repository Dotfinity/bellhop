import { useEffect, useRef, useState, type FormEvent } from "react";
import { ActionButton } from "@/components/action-button";
import { ActionMessageView } from "@/components/action-message";
import { ConfirmPrompt } from "@/components/confirm-prompt";
import { OperateNote } from "@/components/operate-note";
import { TextLink } from "@/components/text-link";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Table, TableBody, TableCaption, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { apiKeysUrl, fetchApiKeys, type Access, type ApiKey, type ApiKeyScope } from "@/lib/api";
import { fieldBorder, selectClass } from "@/lib/field-styles";
import { apiKeyScopeLabel, apiKeyStateLabel, formatUtc, fromUtcInput } from "@/lib/format";
import { canManageApiKeys, canOperate, createApiKey, revokeApiKey, type CreatedApiKey } from "@/lib/operate";
import { useRefreshed } from "@/lib/refreshed";
import { apiKeysHash } from "@/lib/routes";
import { useAccess } from "@/lib/use-access";
import { useAction } from "@/lib/use-action";
import { useReread } from "@/lib/use-reread";
import { cn } from "@/lib/utils";

// The dashboard's API keys, a page at a time in the order the server lists them, with the create and revoke actions.
// A new key is shown once, from this page's state only: nothing stores it, and leaving the page or dismissing it drops
// it. The list is read on entry and after each action, not as the overview changes: reading it marks expired keys, a
// write to the store. A page is the store's, of every dashboard's keys, so it can list fewer, none even, while more
// follow.
export function ApiKeysPage({ after }: { after: string | undefined }) {
  const [key, reread] = useReread("");
  const access = useAccess();
  const { data, error, loading } = useRefreshed(apiKeysUrl(after), fetchApiKeys, key);
  const manage = canManageApiKeys(access);
  const accepted = data?.apiKeys ?? access?.apiKeys ?? true;

  return (
    <>
      <h1 className="text-2xl font-semibold tracking-tight">API keys</h1>
      <p className="text-sm">
        A script or the CLI presents a key in the <code className="font-mono">Bellhop-Api-Key</code> request header. It
        is authenticated with the key's scope and the principal name <code className="font-mono">apikey:</code> followed
        by the key's name, until the key is revoked or expires.
      </p>
      {!accepted && (
        <p data-testid="api-keys-off" className="rounded-md border border-warning/40 bg-warning-surface px-4 py-3 text-sm">
          This dashboard does not accept API keys, so no request is authenticated by one and no key can be created. Call{" "}
          <code className="font-mono">RequireApiKey()</code> on the dashboard's endpoint to accept them. Keys created
          earlier are listed so they can be revoked.
        </p>
      )}
      <ManageNote access={access} />
      {error && (
        <p role="status" data-testid="api-keys-error" className="rounded-md border border-destructive/50 px-4 py-3 text-sm">
          {error.message}
        </p>
      )}
      {manage && accepted && data !== null && <CreateKey onDone={reread} />}
      {data === null ? (
        loading && (
          <p role="status" className="text-sm text-muted-foreground">
            Loading…
          </p>
        )
      ) : (
        <>
          {data.keys.length === 0 ? (
            <p role="status" data-testid="api-keys-empty" className="text-sm text-muted-foreground">
              {data.next !== null
                ? "This page holds no key of this dashboard; the next may."
                : after === undefined
                  ? "No API key is stored."
                  : "No more API keys follow."}
            </p>
          ) : (
            <KeyTable keys={data.keys} manage={manage} onDone={reread} />
          )}
          {(after !== undefined || data.next !== null) && (
            <div role="group" aria-label="Pages of API keys" className="flex flex-wrap gap-4 text-sm">
              {after !== undefined && <TextLink href={apiKeysHash()}>First page</TextLink>}
              {data.next !== null && (
                <TextLink href={apiKeysHash(data.next)} data-testid="api-keys-next">
                  Next page
                </TextLink>
              )}
            </div>
          )}
        </>
      )}
    </>
  );
}

function KeyTable({ keys, manage, onDone }: { keys: ApiKey[]; manage: boolean; onDone: () => void }) {
  return (
    <Table data-testid="api-keys-table">
      <TableCaption className="sr-only">API keys, with their scope, state and expiry</TableCaption>
      <TableHeader>
        <TableRow>
          <TableHead scope="col">Name</TableHead>
          <TableHead scope="col">Scope</TableHead>
          <TableHead scope="col">State</TableHead>
          <TableHead scope="col">Created by</TableHead>
          <TableHead scope="col">Created at</TableHead>
          <TableHead scope="col">Expires at</TableHead>
          {manage && <TableHead scope="col">Actions</TableHead>}
        </TableRow>
      </TableHeader>
      <TableBody>
        {keys.map((apiKey) => (
          <KeyRow key={apiKey.name} apiKey={apiKey} manage={manage} onDone={onDone} />
        ))}
      </TableBody>
    </Table>
  );
}

// Why the page offers no create or revoke, or nothing when it does or access is not known yet.
function ManageNote({ access }: { access: Access | null }) {
  if (access === null || canManageApiKeys(access)) {
    return null;
  }

  return canOperate(access) ? (
    <p data-testid="operate-note" className="rounded-md border px-4 py-3 text-sm">
      This session is authenticated by an API key, and a key cannot create or revoke keys; an operator does that on the
      dashboard.
    </p>
  ) : (
    <OperateNote access={access} />
  );
}

const stateTones: Record<string, string> = {
  active: "border-success/50 text-success",
  revoked: "border-destructive/50 text-destructive",
  expired: "border-muted-foreground/50 text-muted-foreground",
};

function KeyRow({ apiKey, manage, onDone }: { apiKey: ApiKey; manage: boolean; onDone: () => void }) {
  const action = useAction(onDone);
  const revoke = useRef<HTMLButtonElement>(null);
  const active = apiKey.state === "active";

  const cancel = () => {
    action.setConfirming(null);
    revoke.current?.focus();
  };

  return (
    <TableRow data-api-key={apiKey.name} data-api-key-state={apiKey.state}>
      <TableHead scope="row" className="min-w-32 font-medium break-all whitespace-normal">
        {apiKey.name}
      </TableHead>
      <TableCell data-scope={apiKey.scope}>{apiKeyScopeLabel(apiKey.scope)}</TableCell>
      <TableCell>
        <Badge variant="outline" className={stateTones[apiKey.state]}>
          {apiKeyStateLabel(apiKey.state)}
        </Badge>
      </TableCell>
      <TableCell className="break-all whitespace-normal">{apiKey.createdBy}</TableCell>
      <TableCell className="tabular-nums">
        <time dateTime={apiKey.createdAt}>{formatUtc(apiKey.createdAt)}</time>
      </TableCell>
      <TableCell className="tabular-nums" data-expires-at={apiKey.expiresAt ?? "never"}>
        {apiKey.expiresAt === null ? "Never" : <time dateTime={apiKey.expiresAt}>{formatUtc(apiKey.expiresAt)}</time>}
      </TableCell>
      {manage && (
        <TableCell className="min-w-64 whitespace-normal">
          <div className="flex flex-col gap-2">
            {active && (
              <div>
                <ActionButton
                  ref={revoke}
                  variant="outline"
                  size="sm"
                  busy={action.busy}
                  target={apiKey.name}
                  aria-expanded={action.confirming === "revoke"}
                  onClick={() => action.setConfirming("revoke")}
                >
                  Revoke
                </ActionButton>
              </div>
            )}
            {action.confirming === "revoke" && active && (
              <ConfirmPrompt
                question={
                  <>
                    Revoke API key <strong className="break-all">{apiKey.name}</strong>? Every request that presents it is
                    refused from then on, on every node. A revoked key is never active again, and its name is not reused.
                  </>
                }
                target={`revoke of API key ${apiKey.name}`}
                busy={action.busy}
                onConfirm={() =>
                  void action.run(
                    () => revokeApiKey(apiKey.name),
                    (r) => (r.changed ? "Revoked." : "Already revoked or expired: nothing changed."),
                  )
                }
                onCancel={cancel}
              />
            )}
            <ActionMessageView message={action.message} ref={action.messageRef} />
          </div>
        </TableCell>
      )}
    </TableRow>
  );
}

type ExpiryChoice = "30d" | "90d" | "1y" | "never" | "custom";

const dayMs = 24 * 60 * 60 * 1000;

// The expiry the create request sends: an instant in UTC, "never", or null for the server's default of 90 days, which
// the server reckons from its own clock. Undefined while a custom expiry is chosen but not given.
function expiresAtFor(choice: ExpiryChoice, custom: string): string | null | undefined {
  switch (choice) {
    case "30d":
      return new Date(Date.now() + 30 * dayMs).toISOString();
    case "90d":
      return null;
    case "1y": {
      const at = new Date();
      at.setUTCFullYear(at.getUTCFullYear() + 1);
      return at.toISOString();
    }
    case "never":
      return "never";
    default:
      return custom === "" ? undefined : fromUtcInput(custom);
  }
}

function CreateKey({ onDone }: { onDone: () => void }) {
  const action = useAction(onDone);
  const [name, setName] = useState("");
  const [scope, setScope] = useState<ApiKeyScope>("view");
  const [expiry, setExpiry] = useState<ExpiryChoice>("90d");
  const [custom, setCustom] = useState("");
  const [missing, setMissing] = useState(false);
  // The new key, held only here until the operator dismisses it or leaves the page.
  const [created, setCreated] = useState<CreatedApiKey | null>(null);
  const nameField = useRef<HTMLInputElement>(null);
  const restoreFocus = useRef(false);

  useEffect(() => {
    if (created === null && restoreFocus.current) {
      restoreFocus.current = false;
      nameField.current?.focus();
    }
  }, [created]);

  const create = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (action.busy) {
      return;
    }

    const expiresAt = expiresAtFor(expiry, custom);
    if (expiresAt === undefined) {
      setMissing(true);
      return;
    }

    setMissing(false);
    void action.run(
      () => createApiKey(name.trim(), scope, expiresAt),
      (result) => {
        setCreated(result);
        // The next key starts from the defaults again, so operate scope is never carried over unseen.
        setName("");
        setScope("view");
        setExpiry("90d");
        setCustom("");
        return `Created API key ${result.name}.`;
      },
    );
  };

  const dismiss = () => {
    restoreFocus.current = true;
    setCreated(null);
  };

  return (
    <section aria-labelledby="create-key-heading" data-testid="create-key" className="flex flex-col gap-4 rounded-xl border p-4">
      <h2 id="create-key-heading" className="text-lg font-medium">
        Create a key
      </h2>
      {created !== null ? (
        <NewKey created={created} onDismiss={dismiss} />
      ) : (
        <form onSubmit={create} aria-labelledby="create-key-heading" className="flex flex-col gap-4">
          <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-4">
            <div className="flex flex-col gap-1.5">
              <label htmlFor="create-key-name" className="text-sm font-medium">
                Name
              </label>
              <Input
                ref={nameField}
                id="create-key-name"
                name="name"
                value={name}
                onChange={(e) => setName(e.target.value)}
                maxLength={64}
                aria-describedby="create-key-name-hint"
                autoComplete="off"
                spellCheck={false}
                className={cn("font-mono", fieldBorder)}
              />
              <p id="create-key-name-hint" className="text-sm text-muted-foreground">
                Up to 64 lowercase letters, digits, '.', '_' and '-', starting with a letter or a digit. A name is never
                reused, even after its key is revoked.
              </p>
            </div>
            <div className="flex flex-col gap-1.5">
              <label htmlFor="create-key-scope" className="text-sm font-medium">
                Scope
              </label>
              <select
                id="create-key-scope"
                name="scope"
                value={scope}
                onChange={(e) => setScope(e.target.value as ApiKeyScope)}
                aria-describedby="create-key-scope-hint"
                className={cn(selectClass, fieldBorder)}
              >
                <option value="view">View</option>
                <option value="operate">Operate</option>
              </select>
              <p id="create-key-scope-hint" className="text-sm text-muted-foreground">
                View reads only; operate also makes actions. No key can create or revoke keys.
              </p>
            </div>
            <div className="flex flex-col gap-1.5">
              <label htmlFor="create-key-expiry" className="text-sm font-medium">
                Expires
              </label>
              <select
                id="create-key-expiry"
                name="expiry"
                value={expiry}
                onChange={(e) => setExpiry(e.target.value as ExpiryChoice)}
                className={cn(selectClass, fieldBorder)}
              >
                <option value="30d">In 30 days</option>
                <option value="90d">In 90 days</option>
                <option value="1y">In 1 year</option>
                <option value="never">Never</option>
                <option value="custom">At a time of my choosing</option>
              </select>
            </div>
            {expiry === "custom" && (
              <div className="flex flex-col gap-1.5">
                <label htmlFor="create-key-expires-at" className="text-sm font-medium">
                  Expires at (UTC)
                </label>
                <Input
                  id="create-key-expires-at"
                  name="expiresAt"
                  type="datetime-local"
                  value={custom}
                  onChange={(e) => setCustom(e.target.value)}
                  className={fieldBorder}
                />
              </div>
            )}
          </div>
          <div>
            <ActionButton type="submit" busy={action.busy} target="API key">
              Create
            </ActionButton>
          </div>
          {missing && (
            <p role="alert" data-testid="create-key-missing" className="text-sm text-destructive">
              Give the time the key expires at, or choose another expiry.
            </p>
          )}
        </form>
      )}
      <ActionMessageView message={action.message} ref={action.messageRef} />
    </section>
  );
}

type CopyState = "idle" | "copied" | "failed";

// The only place the key is ever shown. It takes focus when it appears, so the operator meets it first.
function NewKey({ created, onDismiss }: { created: CreatedApiKey; onDismiss: () => void }) {
  const panel = useRef<HTMLDivElement>(null);
  const [copy, setCopy] = useState<CopyState>("idle");
  useEffect(() => panel.current?.focus(), []);

  const copyKey = async () => {
    try {
      // The clipboard is absent outside a secure context: the call then throws, and the operator copies by hand.
      await navigator.clipboard.writeText(created.key);
      setCopy("copied");
    } catch {
      setCopy("failed");
    }
  };

  return (
    <div
      ref={panel}
      tabIndex={-1}
      role="group"
      aria-labelledby="new-key-heading"
      aria-describedby="new-key-warning"
      data-testid="new-key"
      className="flex flex-col gap-3 rounded-md border border-warning/40 bg-warning-surface p-4 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring"
    >
      <h3 id="new-key-heading" className="font-medium">
        The new key <span className="break-all">{created.name}</span>, with {apiKeyScopeLabel(created.scope).toLowerCase()}{" "}
        scope, expiring {created.expiresAt === null ? "never" : <time dateTime={created.expiresAt}>{formatUtc(created.expiresAt)}</time>}
      </h3>
      <p id="new-key-warning" className="text-sm font-medium text-warning">
        Copy it now: it is not shown again. The dashboard keeps only a hash of it, so it cannot show it later; a lost key
        is revoked and replaced by a new one.
      </p>
      <code data-testid="new-key-value" className="block rounded-md border bg-background px-3 py-2 font-mono text-sm break-all select-all">
        {created.key}
      </code>
      <div className="flex flex-wrap items-center gap-2">
        <Button type="button" size="sm" onClick={() => void copyKey()}>
          Copy the key
        </Button>
        <Button type="button" variant="outline" size="sm" onClick={onDismiss}>
          Done, I have stored it
        </Button>
      </div>
      <p role="status" data-testid="new-key-copy" className="text-sm">
        {copy === "copied"
          ? "Copied to the clipboard."
          : copy === "failed"
            ? "The browser did not let the page copy it: select the key and copy it."
            : ""}
      </p>
    </div>
  );
}

import { useId, type ReactNode } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import type { JsonSchema } from "@/lib/api";
import { fieldBorder, selectClass, textareaClass } from "@/lib/field-styles";
import type { FieldErrors } from "@/lib/operate";
import { childPath, describe, draftFor, initialDraft, itemPath, newItemDraft, type Draft, type Field } from "@/lib/schema-form";
import { cn } from "@/lib/utils";
import { timeZones } from "@/lib/zones";

interface SchemaFieldProps {
  field: Field;
  root: JsonSchema;
  draft: Draft | undefined;
  onChange: (draft: Draft) => void;
  // The field's path as the server names it in errors: "" for the payload, "Address.Street", "Lines[0]".
  path: string;
  label: string;
  required: boolean;
  errors: FieldErrors;
}

// One field of the generated launch form, and the fields within it. Inputs carry no name and no autocomplete, so a
// payload's values go nowhere but the launch request: not into a URL, and not into the browser's form history.
export function SchemaField(props: SchemaFieldProps) {
  const { field, root, draft } = props;
  const value = draftFor(field, draft, root);
  switch (field.shape.kind) {
    case "object":
      return <ObjectField {...props} draft={value} />;
    case "array":
      return <ArrayField {...props} draft={value} />;
    case "zoned":
      return <ZonedField {...props} draft={value} />;
    default:
      return <InputField {...props} draft={value} />;
  }
}

function describedBy(...ids: (string | null | false)[]): string | undefined {
  const kept = ids.filter((id): id is string => typeof id === "string");
  return kept.length > 0 ? kept.join(" ") : undefined;
}

function RequiredMark({ required }: { required: boolean }) {
  return required ? <span className="font-normal text-muted-foreground"> (required)</span> : null;
}

function Description({ id, schema }: { id: string; schema: JsonSchema }) {
  return schema.description ? (
    <p id={id} className="text-sm text-muted-foreground">
      {schema.description}
    </p>
  ) : null;
}

// The errors at exactly this path, from the page's checks or the server's answer.
function FieldError({ id, messages }: { id: string; messages: string[] | undefined }) {
  return messages && messages.length > 0 ? (
    <p id={id} data-testid="field-error" className="text-sm text-destructive">
      {messages.join(" ")}
    </p>
  ) : null;
}

function InputField({ field, draft, onChange, path, label, required, errors }: SchemaFieldProps & { draft: Draft }) {
  const id = useId();
  const messages = errors[path];
  const invalid = messages !== undefined && messages.length > 0;
  const text = draft.t === "text" ? draft.value : "";
  const set = (value: string) => onChange({ t: "text", value });
  const { schema, shape } = field;
  const common = {
    id,
    "aria-invalid": invalid || undefined,
    "aria-required": required || undefined,
    "aria-describedby": describedBy(schema.description ? `${id}-description` : null, invalid && `${id}-error`),
  };

  let control: ReactNode;
  switch (shape.kind) {
    case "boolean":
      control = (
        <input
          {...common}
          type="checkbox"
          checked={draft.t === "bool" && draft.value}
          onChange={(e) => onChange({ t: "bool", value: e.target.checked })}
          className="size-4 accent-primary"
        />
      );
      break;
    case "choice":
      control = (
        <select {...common} value={text} onChange={(e) => set(e.target.value)} className={cn(selectClass, fieldBorder)}>
          {field.nullable && <option value="">None</option>}
          {shape.options.map((option, i) => (
            <option key={i} value={String(i)}>
              {option.label}
            </option>
          ))}
        </select>
      );
      break;
    case "number":
      control = (
        <Input
          {...common}
          type="number"
          inputMode={shape.integer ? "numeric" : "decimal"}
          step={shape.integer ? 1 : "any"}
          min={schema.minimum}
          max={schema.maximum}
          value={text}
          onChange={(e) => set(e.target.value)}
          autoComplete="off"
          className={fieldBorder}
        />
      );
      break;
    case "local":
      control = (
        <Input {...common} type="datetime-local" step={1} value={text} onChange={(e) => set(e.target.value)} autoComplete="off" className={fieldBorder} />
      );
      break;
    case "text":
      control =
        shape.input === "textarea" ? (
          <textarea {...common} value={text} onChange={(e) => set(e.target.value)} rows={4} autoComplete="off" className={cn(textareaClass, fieldBorder)} />
        ) : (
          <Input
            {...common}
            type={shape.input}
            step={shape.input === "time" ? 1 : undefined}
            value={text}
            onChange={(e) => set(e.target.value)}
            autoComplete={shape.input === "password" ? "new-password" : "off"}
            spellCheck={shape.input === "text" ? undefined : false}
            className={fieldBorder}
          />
        );
      break;
    default:
      control = (
        <textarea
          {...common}
          value={text}
          onChange={(e) => set(e.target.value)}
          rows={path === "" ? 8 : 4}
          autoComplete="off"
          spellCheck={false}
          className={cn(textareaClass, "font-mono", fieldBorder)}
        />
      );
  }

  const json = shape.kind === "json";
  return (
    <div className="flex flex-col gap-1.5" data-field={path} data-kind={json ? "json" : shape.kind === "text" ? shape.input : shape.kind}>
      {shape.kind === "boolean" ? (
        <div className="flex items-center gap-2">
          {control}
          <label htmlFor={id} className="text-sm font-medium">
            {label}
            <RequiredMark required={required} />
          </label>
        </div>
      ) : (
        <>
          <label htmlFor={id} className="text-sm font-medium">
            {label}
            {json && <span className="font-normal text-muted-foreground"> (JSON)</span>}
            <RequiredMark required={required} />
          </label>
          {control}
        </>
      )}
      <Description id={`${id}-description`} schema={schema} />
      <FieldError id={`${id}-error`} messages={errors[path]} />
    </div>
  );
}

function ZonedField({ field, draft, onChange, path, label, required, errors }: SchemaFieldProps & { draft: Draft }) {
  const id = useId();
  const value = draft.t === "zoned" ? draft : { t: "zoned" as const, date: "", time: "", zone: "UTC" };
  const messages = errors[path];
  const invalid = messages !== undefined && messages.length > 0;
  const described = describedBy(field.schema.description ? `${id}-description` : null, invalid && `${id}-error`);
  const common = { "aria-invalid": invalid || undefined, "aria-describedby": described, autoComplete: "off", className: fieldBorder };

  return (
    <fieldset className="flex flex-col gap-1.5" data-field={path} data-kind="date-time">
      <legend className="text-sm font-medium">
        {label}
        <RequiredMark required={required} />
      </legend>
      <div className="grid gap-3 sm:grid-cols-3">
        <div className="flex flex-col gap-1">
          <label htmlFor={`${id}-date`} className="text-sm text-muted-foreground">
            Date
          </label>
          <Input {...common} id={`${id}-date`} type="date" value={value.date} onChange={(e) => onChange({ ...value, date: e.target.value })} />
        </div>
        <div className="flex flex-col gap-1">
          <label htmlFor={`${id}-time`} className="text-sm text-muted-foreground">
            Time
          </label>
          <Input {...common} id={`${id}-time`} type="time" step={1} value={value.time} onChange={(e) => onChange({ ...value, time: e.target.value })} />
        </div>
        <div className="flex flex-col gap-1">
          <label htmlFor={`${id}-zone`} className="text-sm text-muted-foreground">
            Time zone
          </label>
          <ZoneSelect
            id={`${id}-zone`}
            value={value.zone}
            onChange={(zone) => onChange({ ...value, zone })}
            aria-describedby={described}
            aria-invalid={invalid || undefined}
          />
        </div>
      </div>
      <Description id={`${id}-description`} schema={field.schema} />
      <FieldError id={`${id}-error`} messages={messages} />
    </fieldset>
  );
}

interface ZoneSelectProps {
  id: string;
  value: string;
  onChange: (zone: string) => void;
  disabled?: boolean;
  "aria-describedby"?: string;
  "aria-invalid"?: boolean;
}

// The browser's IANA zones, and UTC.
export function ZoneSelect({ id, value, onChange, disabled, ...aria }: ZoneSelectProps) {
  const zones = timeZones();
  return (
    <select id={id} value={value} onChange={(e) => onChange(e.target.value)} disabled={disabled} className={cn(selectClass, fieldBorder)} {...aria}>
      {!zones.includes(value) && <option value={value}>{value}</option>}
      {zones.map((zone) => (
        <option key={zone} value={zone}>
          {zone}
        </option>
      ))}
    </select>
  );
}

// A nullable object or array is left out until the operator chooses to give it; it is then sent as null.
function LeaveEmpty({ label, present, onToggle }: { label: string; present: boolean; onToggle: (present: boolean) => void }) {
  const id = useId();
  return (
    <div className="flex items-center gap-2">
      <input id={id} type="checkbox" checked={!present} onChange={(e) => onToggle(!e.target.checked)} data-testid="leave-empty" className="size-4 accent-primary" />
      <label htmlFor={id} className="text-sm">
        Leave {label} empty
      </label>
    </div>
  );
}

function Group({ path, kind, label, required, schema, errors, children }: {
  path: string;
  kind: string;
  label: string;
  required: boolean;
  schema: JsonSchema;
  errors: FieldErrors;
  children: ReactNode;
}) {
  const id = useId();
  const messages = errors[path];
  const invalid = messages !== undefined && messages.length > 0;
  return (
    <fieldset
      data-field={path}
      data-kind={kind}
      aria-describedby={describedBy(schema.description ? `${id}-description` : null, invalid && `${id}-error`)}
      className="flex min-w-0 flex-col gap-4 rounded-md border border-muted-foreground/70 p-3"
    >
      <legend className="px-1 text-sm font-medium">
        {label}
        <RequiredMark required={required} />
      </legend>
      <Description id={`${id}-description`} schema={schema} />
      <FieldError id={`${id}-error`} messages={messages} />
      {children}
    </fieldset>
  );
}

function ObjectField({ field, root, draft, onChange, path, label, required, errors }: SchemaFieldProps & { draft: Draft }) {
  if (field.shape.kind !== "object" || draft.t !== "object") {
    return null;
  }

  const shape = field.shape;
  const toggle = (present: boolean) => {
    if (!present) {
      onChange({ ...draft, present });
      return;
    }

    // Fields given before the object was left empty are kept, so taking it back loses nothing.
    const fields = { ...draft.fields };
    for (const property of shape.properties) {
      fields[property.name] ??= initialDraft(describe(property.schema, root, field.depth + 1), root);
    }

    onChange({ t: "object", present, fields });
  };

  return (
    <Group path={path} kind="object" label={label} required={required} schema={field.schema} errors={errors}>
      {field.nullable && <LeaveEmpty label={label} present={draft.present} onToggle={toggle} />}
      {draft.present &&
        shape.properties.map((property) => {
          const child = describe(property.schema, root, field.depth + 1);
          return (
            <SchemaField
              key={property.name}
              field={child}
              root={root}
              draft={draft.fields[property.name]}
              onChange={(next) => onChange({ ...draft, fields: { ...draft.fields, [property.name]: next } })}
              path={childPath(path, property.name)}
              label={child.schema.title ?? property.name}
              required={shape.required.has(property.name)}
              errors={errors}
            />
          );
        })}
      {draft.present && shape.properties.length === 0 && <p className="text-sm text-muted-foreground">This has no fields.</p>}
    </Group>
  );
}

function ArrayField({ field, root, draft, onChange, path, label, required, errors }: SchemaFieldProps & { draft: Draft }) {
  if (field.shape.kind !== "array" || draft.t !== "array") {
    return null;
  }

  const item = describe(field.shape.items, root, field.depth + 1);
  const items = draft.items;
  // Keys only tell React's list items apart; they never reach the payload.
  const nextKey = items.reduce((next, entry) => Math.max(next, entry.key + 1), 0);
  const add = () => onChange({ ...draft, items: [...items, { key: nextKey, value: newItemDraft(item, root) }] });
  const remove = (key: number) => onChange({ ...draft, items: items.filter((entry) => entry.key !== key) });

  return (
    <Group path={path} kind="array" label={label} required={required} schema={field.schema} errors={errors}>
      {field.nullable && <LeaveEmpty label={label} present={draft.present} onToggle={(present) => onChange({ ...draft, present })} />}
      {draft.present && (
        <>
          {items.length === 0 ? (
            <p className="text-sm text-muted-foreground" data-testid="array-empty">
              No items.
            </p>
          ) : (
            <ol className="flex flex-col gap-3">
              {items.map((entry, i) => {
                const itemLabel = `${label} item ${i + 1}`;
                return (
                  <li key={entry.key} className="flex flex-col gap-2" data-testid="array-item">
                    <SchemaField
                      field={item}
                      root={root}
                      draft={entry.value}
                      onChange={(next) => onChange({ ...draft, items: items.map((e) => (e.key === entry.key ? { key: e.key, value: next } : e)) })}
                      path={itemPath(path, i)}
                      label={itemLabel}
                      required={false}
                      errors={errors}
                    />
                    <div>
                      <Button type="button" variant="outline" size="sm" onClick={() => remove(entry.key)} data-testid="array-remove">
                        Remove<span className="sr-only"> {itemLabel}</span>
                      </Button>
                    </div>
                  </li>
                );
              })}
            </ol>
          )}
          <div>
            <Button type="button" variant="outline" size="sm" onClick={add} data-testid="array-add">
              Add an item<span className="sr-only"> to {label}</span>
            </Button>
          </div>
        </>
      )}
    </Group>
  );
}

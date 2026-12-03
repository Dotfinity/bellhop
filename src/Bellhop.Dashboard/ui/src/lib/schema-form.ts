import type { JsonSchema } from "@/lib/api";
import type { FieldErrors } from "@/lib/operate";
import { browserZone, zonedInstant } from "@/lib/zones";

// The launch form, generated from a job type's payload schema (JSON Schema 2020-12 as System.Text.Json exports it,
// with the dashboard's DataAnnotations keywords): what each field is, what it starts as, and the payload it gives.
// The checks here are a convenience: the server applies the type's rules to every launch whatever the page found.

// How deep the form nests objects and arrays; anything deeper, and a $ref chain that never ends, is a JSON field.
const maxDepth = 8;
const maxRefChain = 16;

export type TextInput = "text" | "email" | "url" | "password" | "date" | "time" | "textarea";

export interface ChoiceOption {
  value: unknown;
  label: string;
}

export type FieldShape =
  | { kind: "text"; input: TextInput }
  | { kind: "number"; integer: boolean }
  | { kind: "boolean" }
  | { kind: "choice"; options: ChoiceOption[] }
  // A date, a time and a time zone, sent as an instant with that zone's offset.
  | { kind: "zoned" }
  // A date and a time, sent without an offset.
  | { kind: "local" }
  | { kind: "object"; properties: { name: string; schema: JsonSchema | boolean }[]; required: ReadonlySet<string> }
  | { kind: "array"; items: JsonSchema | boolean }
  // Any shape the form has no input for, dictionaries included: JSON text, parsed when the form is sent.
  | { kind: "json" };

export interface Field {
  schema: JsonSchema;
  nullable: boolean;
  depth: number;
  shape: FieldShape;
}

// What a field holds while it is edited: input text as typed, so nothing is lost to a conversion until it is sent.
export type Draft =
  | { t: "text"; value: string }
  | { t: "bool"; value: boolean }
  | { t: "zoned"; date: string; time: string; zone: string }
  | { t: "object"; present: boolean; fields: Record<string, Draft> }
  | { t: "array"; present: boolean; items: { key: number; value: Draft }[] };

// A JSON pointer within the schema ("#/properties/Address"), or undefined where it names nothing there.
function pointer(root: JsonSchema, ref: string): unknown {
  if (!ref.startsWith("#")) {
    return undefined;
  }

  let node: unknown = root;
  const path = ref.slice(1);
  if (path === "") {
    return node;
  }

  if (!path.startsWith("/")) {
    return undefined;
  }

  for (const raw of path.slice(1).split("/")) {
    let token: string;
    try {
      token = decodeURIComponent(raw).replace(/~1/g, "/").replace(/~0/g, "~");
    } catch {
      return undefined;
    }

    if (typeof node !== "object" || node === null || !Object.prototype.hasOwnProperty.call(node, token)) {
      return undefined;
    }

    node = (node as Record<string, unknown>)[token];
  }

  return node;
}

// The schema a node stands for, its $ref followed from the root; keywords beside the $ref (a title, writeOnly) win.
// Null when the reference names nothing usable.
function resolve(node: JsonSchema | boolean, root: JsonSchema): JsonSchema | null {
  if (typeof node === "boolean") {
    return null;
  }

  let current: JsonSchema = node;
  for (let hops = 0; current.$ref !== undefined; hops++) {
    if (hops >= maxRefChain) {
      return null;
    }

    const target = pointer(root, current.$ref);
    if (typeof target !== "object" || target === null || Array.isArray(target)) {
      return null;
    }

    const { $ref: _ref, ...beside } = current;
    current = { ...(target as JsonSchema), ...beside };
  }

  return current;
}

function types(schema: JsonSchema): string[] {
  return Array.isArray(schema.type) ? schema.type : schema.type === undefined ? [] : [schema.type];
}

const isNullSchema = (s: JsonSchema | boolean) => typeof s === "object" && types(s).length === 1 && types(s)[0] === "null";

function textInput(schema: JsonSchema): TextInput | "zoned" | "local" {
  switch (schema.format) {
    case "date":
      return "date";
    case "date-time":
      return "zoned";
    case "local-date-time":
      return "local";
    case "time":
      return "time";
    case "multiline":
      return "textarea";
  }

  if (schema.writeOnly === true || schema.format === "password") {
    return "password";
  }

  return schema.format === "email" ? "email" : schema.format === "uri" ? "url" : "text";
}

// What a schema node is as a form field, at a depth of nesting.
export function describe(node: JsonSchema | boolean, root: JsonSchema, depth: number): Field {
  const schema = resolve(node, root);
  if (schema === null) {
    return { schema: typeof node === "object" ? node : {}, nullable: true, depth, shape: { kind: "json" } };
  }

  const listed = types(schema);
  const alternatives = schema.oneOf ?? [];
  const nullable = listed.includes("null") || alternatives.some(isNullSchema) || (schema.enum ?? []).includes(null);
  const base = listed.filter((t) => t !== "null");
  const field = (shape: FieldShape): Field => ({ schema, nullable, depth, shape });

  const constants = alternatives.filter((a) => !isNullSchema(a));
  if (constants.length > 0 && constants.every((a) => typeof a === "object" && a.const !== undefined)) {
    return field({
      kind: "choice",
      options: constants.map((a) => {
        const option = a as JsonSchema;
        return { value: option.const, label: option.title ?? String(option.const) };
      }),
    });
  }

  if (schema.enum !== undefined && schema.oneOf === undefined) {
    const values = schema.enum.filter((v) => v !== null);
    if (values.length > 0 && values.every((v) => typeof v === "string" || typeof v === "number")) {
      return field({ kind: "choice", options: values.map((v) => ({ value: v, label: String(v) })) });
    }
  }

  if (schema.oneOf !== undefined || schema.anyOf !== undefined) {
    return field({ kind: "json" });
  }

  const numeric = base.filter((t) => t === "integer" || t === "number");
  // Numbers the serializer also reads from strings (JsonNumberHandling.AllowReadingFromString) are typed both ways.
  if (numeric.length === 1 && base.every((t) => t === numeric[0] || t === "string")) {
    return field({ kind: "number", integer: numeric[0] === "integer" });
  }

  if (base.length !== 1) {
    return field(base.length === 0 && schema.properties !== undefined && depth < maxDepth ? objectShape(schema) : { kind: "json" });
  }

  switch (base[0]) {
    case "string": {
      const input = textInput(schema);
      return field(input === "zoned" ? { kind: "zoned" } : input === "local" ? { kind: "local" } : { kind: "text", input });
    }
    case "boolean":
      return field(
        nullable
          ? { kind: "choice", options: [{ value: true, label: "Yes" }, { value: false, label: "No" }] }
          : { kind: "boolean" },
      );
    case "object":
      return field(schema.properties !== undefined && depth < maxDepth ? objectShape(schema) : { kind: "json" });
    case "array":
      return field(schema.items !== undefined && typeof schema.items === "object" && depth < maxDepth ? { kind: "array", items: schema.items } : { kind: "json" });
    default:
      return field({ kind: "json" });
  }
}

function objectShape(schema: JsonSchema): FieldShape {
  return {
    kind: "object",
    properties: Object.entries(schema.properties ?? {}).map(([name, property]) => ({ name, schema: property })),
    required: new Set(schema.required ?? []),
  };
}

// The payload field of a job type: its whole schema, or JSON text where the node gave none. The payload is always
// given, even where its schema allows null (a reference type's), since the server reads null as {} anyway.
export function describeRoot(schema: JsonSchema | null): Field {
  return schema === null ? { schema: {}, nullable: false, depth: 0, shape: { kind: "json" } } : { ...describe(schema, schema, 0), nullable: false };
}

function defaultText(value: unknown): string {
  return typeof value === "string" ? value : typeof value === "number" || typeof value === "boolean" ? String(value) : "";
}

// What a field starts as: the schema's default where it gives one, else empty, a nullable object or array left out.
export function initialDraft(field: Field, root: JsonSchema): Draft {
  const fallback = field.schema.default;
  switch (field.shape.kind) {
    case "boolean":
      return { t: "bool", value: fallback === true };
    case "choice": {
      const options = field.shape.options;
      const at = options.findIndex((o) => o.value === fallback);
      return { t: "text", value: at >= 0 ? String(at) : field.nullable ? "" : "0" };
    }
    case "zoned":
      return { t: "zoned", date: "", time: "", zone: browserZone() };
    case "object": {
      if (field.nullable) {
        return { t: "object", present: false, fields: {} };
      }

      const fields: Record<string, Draft> = {};
      for (const property of field.shape.properties) {
        fields[property.name] = initialDraft(describe(property.schema, root, field.depth + 1), root);
      }

      return { t: "object", present: true, fields };
    }
    case "array":
      return { t: "array", present: !field.nullable, items: [] };
    case "json":
      return { t: "text", value: field.depth === 0 ? "{}" : fallback === undefined ? "" : JSON.stringify(fallback, null, 2) };
    default:
      return { t: "text", value: defaultText(fallback) };
  }
}

// What a new item of an array starts as: given, even where its type allows null, since an item is added to be filled.
export function newItemDraft(field: Field, root: JsonSchema): Draft {
  return initialDraft({ ...field, nullable: false }, root);
}

// A draft of the right kind for the field, so a draft kept from another schema never reaches the wrong input.
export function draftFor(field: Field, draft: Draft | undefined, root: JsonSchema): Draft {
  const wanted =
    field.shape.kind === "boolean"
      ? "bool"
      : field.shape.kind === "zoned" || field.shape.kind === "object" || field.shape.kind === "array"
        ? field.shape.kind
        : "text";
  return draft !== undefined && draft.t === wanted ? draft : initialDraft(field, root);
}

export function childPath(parent: string, name: string): string {
  return parent === "" ? name : `${parent}.${name}`;
}

export function itemPath(parent: string, index: number): string {
  return `${parent}[${index}]`;
}

// Left out of its object, so the server takes the member's default.
const omitted = Symbol("omitted");

interface Building {
  root: JsonSchema;
  errors: FieldErrors;
}

function fail(building: Building, path: string, message: string) {
  (building.errors[path] ??= []).push(message);
}

function characters(text: string): string {
  return text.length === 1 ? "1 character" : `${text.length} characters`;
}

function checkLength(building: Building, path: string, schema: JsonSchema, text: string) {
  if (schema.minLength !== undefined && text.length < schema.minLength) {
    fail(building, path, `Give at least ${schema.minLength} characters; this has ${characters(text)}.`);
  }

  if (schema.maxLength !== undefined && text.length > schema.maxLength) {
    fail(building, path, `Give at most ${schema.maxLength} characters; this has ${characters(text)}.`);
  }
}

function checkRange(building: Building, path: string, schema: JsonSchema, n: number) {
  if (schema.minimum !== undefined && n < schema.minimum) {
    fail(building, path, `Give ${schema.minimum} or more.`);
  }

  if (schema.maximum !== undefined && n > schema.maximum) {
    fail(building, path, `Give ${schema.maximum} or less.`);
  }

  if (schema.exclusiveMinimum !== undefined && n <= schema.exclusiveMinimum) {
    fail(building, path, `Give more than ${schema.exclusiveMinimum}.`);
  }

  if (schema.exclusiveMaximum !== undefined && n >= schema.exclusiveMaximum) {
    fail(building, path, `Give less than ${schema.exclusiveMaximum}.`);
  }
}

// An empty input: null where the field may be null, else left out so the server takes its default, refused when
// the field is required.
function empty(building: Building, field: Field, path: string, required: boolean, emptyValue: unknown = omitted): unknown {
  if (required) {
    fail(building, path, "Give a value: this field is required.");
  }

  return field.nullable ? null : emptyValue;
}

const withSeconds = (time: string) => (/^\d{2}:\d{2}$/.test(time) ? `${time}:00` : time);

function build(building: Building, field: Field, draft: Draft, path: string, required: boolean): unknown {
  const { schema, shape } = field;
  switch (shape.kind) {
    case "boolean":
      return draft.t === "bool" ? draft.value : false;
    case "choice": {
      const text = draft.t === "text" ? draft.value : "";
      const option = text === "" ? undefined : shape.options[Number(text)];
      return option === undefined ? empty(building, field, path, required) : option.value;
    }
    case "number": {
      const text = draft.t === "text" ? draft.value.trim() : "";
      if (text === "") {
        return empty(building, field, path, required);
      }

      const n = Number(text);
      if (!Number.isFinite(n)) {
        fail(building, path, "Give a number.");
        return omitted;
      }

      if (shape.integer && !Number.isInteger(n)) {
        fail(building, path, "Give a whole number.");
        return omitted;
      }

      checkRange(building, path, schema, n);
      return n;
    }
    case "text": {
      const text = draft.t === "text" ? draft.value : "";
      // A plain string may be empty; a date or a time cannot be read from empty text.
      const plain = shape.input !== "date" && shape.input !== "time";
      if (text === "" || (!plain && text.trim() === "")) {
        return empty(building, field, path, required, plain ? "" : omitted);
      }

      return checked(building, path, schema, shape.input === "time" ? withSeconds(text) : text, required);
    }
    case "local": {
      const text = draft.t === "text" ? draft.value : "";
      if (text === "") {
        return empty(building, field, path, required);
      }

      const [date = "", time = ""] = text.split("T");
      if (zonedInstant(date, time, "UTC") === null) {
        fail(building, path, "Give a date and a time.");
        return omitted;
      }

      return `${date}T${withSeconds(time)}`;
    }
    case "zoned": {
      if (draft.t !== "zoned" || (draft.date === "" && draft.time === "")) {
        return empty(building, field, path, required);
      }

      if (draft.date === "" || draft.time === "") {
        fail(building, path, "Give both a date and a time.");
        return omitted;
      }

      const instant = zonedInstant(draft.date, draft.time, draft.zone);
      if (instant === null) {
        fail(building, path, "Give a date, a time and a time zone the browser knows.");
        return omitted;
      }

      return instant;
    }
    case "object": {
      if (draft.t !== "object" || !draft.present) {
        return null;
      }

      const value: Record<string, unknown> = {};
      for (const property of shape.properties) {
        const child = describe(property.schema, building.root, field.depth + 1);
        const built = build(
          building,
          child,
          draftFor(child, draft.fields[property.name], building.root),
          childPath(path, property.name),
          shape.required.has(property.name),
        );
        if (built !== omitted) {
          value[property.name] = built;
        }
      }

      return value;
    }
    case "array": {
      if (draft.t !== "array" || !draft.present) {
        return null;
      }

      const item = describe(shape.items, building.root, field.depth + 1);
      const values = draft.items.map((entry, i) => {
        const built = build(building, item, draftFor(item, entry.value, building.root), itemPath(path, i), false);
        if (built !== omitted) {
          return built;
        }

        // An item has no default to fall back on, unlike a member left out of its object.
        if (!(itemPath(path, i) in building.errors)) {
          fail(building, itemPath(path, i), "Give a value, or remove the item.");
        }

        return null;
      });
      if (schema.minItems !== undefined && values.length < schema.minItems) {
        fail(building, path, `Add at least ${schema.minItems} ${schema.minItems === 1 ? "item" : "items"}.`);
      }

      if (schema.maxItems !== undefined && values.length > schema.maxItems) {
        fail(building, path, `Give at most ${schema.maxItems} ${schema.maxItems === 1 ? "item" : "items"}.`);
      }

      return values;
    }
    default: {
      const text = draft.t === "text" ? draft.value : "";
      if (text.trim() === "") {
        return field.depth === 0 ? {} : empty(building, field, path, required);
      }

      try {
        return JSON.parse(text) as unknown;
      } catch {
        fail(building, path, "This is not valid JSON.");
        return omitted;
      }
    }
  }
}

function checked(building: Building, path: string, schema: JsonSchema, text: string, required: boolean): string {
  if (required && text.trim() === "") {
    fail(building, path, "Give a value: this field is required.");
  }

  checkLength(building, path, schema, text);
  return text;
}

export interface BuiltPayload {
  payload: unknown;
  // The fields the page refuses before sending, by path as the server names them; empty when it sends.
  errors: FieldErrors;
}

// The payload the form's drafts give, with the fields that break the schema's rules.
export function buildPayload(field: Field, draft: Draft | undefined, root: JsonSchema | null): BuiltPayload {
  const building: Building = { root: root ?? {}, errors: {} };
  const payload = build(building, field, draftFor(field, draft, building.root), "", false);
  return { payload: payload === omitted ? {} : payload, errors: building.errors };
}

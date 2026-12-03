// The theme's input border is too faint to mark a field's edge at 3:1, so form fields use a darker one.
export const fieldBorder = "border-muted-foreground/70";

export const selectClass =
  "h-9 w-full min-w-0 rounded-md border bg-background px-3 py-1 text-base shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 disabled:cursor-not-allowed disabled:opacity-50 md:text-sm dark:bg-input/30";

export const textareaClass =
  "w-full min-w-0 rounded-md border bg-background px-3 py-2 text-base shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 disabled:cursor-not-allowed disabled:opacity-50 aria-invalid:border-destructive md:text-sm dark:bg-input/30";

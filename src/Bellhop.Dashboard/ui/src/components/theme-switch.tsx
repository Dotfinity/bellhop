import { Button } from "@/components/ui/button";
import type { Theme } from "@/lib/theme";

const themes: { value: Theme; label: string }[] = [
  { value: "light", label: "Light" },
  { value: "dark", label: "Dark" },
  { value: "system", label: "System" },
];

export function ThemeSwitch({ theme, onChange }: { theme: Theme; onChange: (theme: Theme) => void }) {
  return (
    <div role="group" aria-label="Theme" className="inline-flex rounded-md border p-0.5">
      {themes.map((t) => (
        <Button
          key={t.value}
          type="button"
          size="sm"
          variant={theme === t.value ? "secondary" : "ghost"}
          aria-pressed={theme === t.value}
          onClick={() => onChange(t.value)}
        >
          {t.label}
        </Button>
      ))}
    </div>
  );
}

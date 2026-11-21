import { useCallback, useEffect, useState } from "react";

export type Theme = "light" | "dark" | "system";

const storageKey = "bellhop-dashboard-theme";

// Storage can be missing or refuse access (private windows, blocked site data); the theme then lasts for the page only.
function readStored(): Theme {
  try {
    const stored = window.localStorage.getItem(storageKey);
    return stored === "light" || stored === "dark" ? stored : "system";
  } catch {
    return "system";
  }
}

function store(theme: Theme) {
  try {
    if (theme === "system") {
      window.localStorage.removeItem(storageKey);
    } else {
      window.localStorage.setItem(storageKey, theme);
    }
  } catch {
    // Only this page keeps the choice.
  }
}

function apply(theme: Theme) {
  const dark = theme === "dark" || (theme === "system" && window.matchMedia("(prefers-color-scheme: dark)").matches);
  document.documentElement.classList.toggle("dark", dark);
}

export function useTheme(): [Theme, (theme: Theme) => void] {
  const [theme, setTheme] = useState<Theme>(readStored);

  useEffect(() => {
    apply(theme);
    if (theme !== "system") {
      return;
    }

    const media = window.matchMedia("(prefers-color-scheme: dark)");
    const follow = () => apply("system");
    media.addEventListener("change", follow);
    return () => media.removeEventListener("change", follow);
  }, [theme]);

  const choose = useCallback((next: Theme) => {
    store(next);
    setTheme(next);
  }, []);

  return [theme, choose];
}

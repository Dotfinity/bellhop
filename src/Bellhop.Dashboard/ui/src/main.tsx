import { StrictMode, useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import { Shell } from "@/components/shell";
import { useLiveOverview } from "@/lib/live";
import { OverviewPage } from "@/pages/overview-page";
import "./index.css";

function currentPage() {
  return window.location.hash.startsWith("#/") ? window.location.hash : "#/";
}

function App() {
  const [page, setPage] = useState(currentPage);
  const live = useLiveOverview();

  useEffect(() => {
    const follow = () => setPage(currentPage());
    window.addEventListener("hashchange", follow);
    return () => window.removeEventListener("hashchange", follow);
  }, []);

  return (
    <Shell current={page} worker={live.overview?.worker ?? null} transport={live.transport} error={live.error}>
      <OverviewPage overview={live.overview} />
    </Shell>
  );
}

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);

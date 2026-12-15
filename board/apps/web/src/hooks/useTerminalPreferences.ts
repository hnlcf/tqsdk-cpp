import { createEffect, createSignal, onCleanup, onMount } from "solid-js";
import {
  readChartGrid,
  readChartMode,
  readDensity,
  readFocusMode,
  readPeriod,
  readSelected,
  readTheme,
  saveChartGrid,
  saveChartMode,
  saveDensity,
  saveFocusMode,
  savePeriod,
  saveSelected,
  saveTheme,
  type Theme,
  type View,
} from "../lib/storage";
import type { KlineAdjust } from "../api/client";

function initialView(): View {
  const query = new URLSearchParams(window.location.search).get("view");
  return query === "futures" || query === "options" || query === "ops" || query === "admin"
    ? query
    : "terminal";
}

/** Owns terminal-level view/layout preferences and their persistence. */
export function useTerminalPreferences() {
  const [view, setView] = createSignal<View>(initialView());
  const [theme, setTheme] = createSignal<Theme>(readTheme());
  const [density, setDensity] = createSignal<"standard" | "compact">(readDensity());
  const [focusMode, setFocusMode] = createSignal(readFocusMode());
  const [chartGrid, setChartGrid] = createSignal<"1x1" | "2x2" | "2x4">(readChartGrid());
  const [selected, setSelected] = createSignal(readSelected());
  const [period, setPeriod] = createSignal(readPeriod());
  const [chartMode, setChartMode] = createSignal<"kline" | "time">(readChartMode());
  const [adjustMode, setAdjustMode] = createSignal<KlineAdjust>("none");

  onMount(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (!event.altKey || event.ctrlKey || event.metaKey) return;
      const target = event.target as HTMLElement | null;
      if (target && ["INPUT", "TEXTAREA", "SELECT"].includes(target.tagName)) return;
      const key = event.key.toLowerCase();
      if (key === "d") {
        event.preventDefault();
        setDensity((value) => (value === "compact" ? "standard" : "compact"));
      } else if (key === "f") {
        event.preventDefault();
        setFocusMode((value) => !value);
      } else if (key === "g") {
        event.preventDefault();
        setChartGrid((value) => (value === "1x1" ? "2x2" : value === "2x2" ? "2x4" : "1x1"));
      }
    };
    window.addEventListener("keydown", onKeyDown);
    onCleanup(() => window.removeEventListener("keydown", onKeyDown));
  });

  createEffect(() => {
    document.documentElement.dataset.theme = theme();
    document.documentElement.dataset.density = density();
    saveTheme(theme());
    saveDensity(density());
    saveFocusMode(focusMode());
    saveChartGrid(chartGrid());
  });

  createEffect(() => {
    saveSelected(selected());
  });

  createEffect(() => {
    savePeriod(period());
  });

  createEffect(() => {
    saveChartMode(chartMode());
  });

  createEffect(() => {
    const url = new URL(window.location.href);
    if (view() === "terminal") url.searchParams.delete("view");
    else url.searchParams.set("view", view());
    if (theme() === "dark") url.searchParams.delete("theme");
    else url.searchParams.set("theme", theme());
    window.history.replaceState(null, "", url);
  });

  return {
    view,
    setView,
    theme,
    setTheme,
    density,
    setDensity,
    focusMode,
    setFocusMode,
    chartGrid,
    setChartGrid,
    selected,
    setSelected,
    period,
    setPeriod,
    chartMode,
    setChartMode,
    adjustMode,
    setAdjustMode,
  };
}

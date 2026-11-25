import { createEffect, createMemo, createSignal, type Accessor } from "solid-js";
import { normalizeInstrumentId } from "../lib/instruments";
import {
  createWatchlistGroup,
  readWatchlists,
  saveWatchlists,
  type WatchlistGroup,
} from "../lib/storage";

interface Options {
  selected: Accessor<string>;
  onSelect: (symbol: string, navigate?: boolean) => void;
  notify: (message: string) => void;
}

/**
 * Owns watchlist groups, active-group switching and localStorage
 * synchronization. App only coordinates the selected symbol and navigation.
 */
export function useWatchlists(options: Options) {
  const initial = readWatchlists();
  const [groups, setGroups] = createSignal<WatchlistGroup[]>(initial.groups);
  const [activeId, setActiveId] = createSignal(initial.activeId);

  const activeGroup = createMemo(
    () => groups().find((group) => group.id === activeId()) ?? groups()[0],
  );
  const symbols = createMemo(() => activeGroup()?.symbols ?? []);

  function updateActiveGroup(updater: (symbols: string[]) => string[]) {
    setGroups((current) =>
      current.map((group) =>
        group.id === activeId() ? { ...group, symbols: updater(group.symbols) } : group,
      ),
    );
  }

  function addSymbol(input: string) {
    const symbol = normalizeInstrumentId(input);
    if (!symbol) return;
    if (!symbol.includes(".")) {
      options.notify("请输入带交易所的合约，例如 SHFE.rb2701");
      return;
    }
    updateActiveGroup((current) =>
      current.includes(symbol) ? current : [...current, symbol],
    );
    options.onSelect(symbol, true);
  }

  function removeSymbol(symbol: string) {
    const current = symbols();
    if (current.length <= 1) {
      options.notify("自选列表至少保留一个合约");
      return;
    }
    updateActiveGroup((items) => items.filter((item) => item !== symbol));
    if (symbol === options.selected()) {
      options.onSelect(current.find((item) => item !== symbol) ?? current[0], false);
    }
  }

  function moveSymbol(symbol: string, direction: -1 | 1) {
    updateActiveGroup((items) => {
      const index = items.indexOf(symbol);
      const target = index + direction;
      if (index < 0 || target < 0 || target >= items.length) return items;
      const next = items.slice();
      [next[index], next[target]] = [next[target], next[index]];
      return next;
    });
  }

  function reorderSymbol(source: string, target: string) {
    if (source === target) return;
    updateActiveGroup((items) => {
      const from = items.indexOf(source);
      const to = items.indexOf(target);
      if (from < 0 || to < 0) return items;
      const next = items.slice();
      const [moved] = next.splice(from, 1);
      next.splice(to, 0, moved);
      return next;
    });
  }

  function selectGroup(id: string) {
    setActiveId(id);
    const next = groups().find((group) => group.id === id);
    if (next?.symbols.length) options.onSelect(next.symbols[0], false);
  }

  function addGroup(name: string) {
    const group = createWatchlistGroup(name);
    setGroups((current) => [...current, group]);
    setActiveId(group.id);
  }

  function renameGroup(id: string, name: string) {
    const nextName = name.trim();
    if (!nextName) return;
    setGroups((current) =>
      current.map((group) => (group.id === id ? { ...group, name: nextName } : group)),
    );
  }

  function removeGroup(id: string) {
    const current = groups();
    if (current.length <= 1) {
      options.notify("至少保留一个自选列表");
      return;
    }
    const next = current.filter((group) => group.id !== id);
    setGroups(next);
    if (activeId() === id) setActiveId(next[0].id);
  }

  createEffect(() => saveWatchlists(groups(), activeId()));

  return {
    groups,
    activeId,
    activeGroup,
    symbols,
    addSymbol,
    removeSymbol,
    moveSymbol,
    reorderSymbol,
    selectGroup,
    addGroup,
    renameGroup,
    removeGroup,
  };
}

import { useCallback, useEffect, useMemo, useState } from "react";
import { useGraphMeta } from "./graphMeta";
import type { BlockTestAnswer, BlueprintRequest, BlueprintSent, BlueprintStage, BuildListData, ItemFlag, LocomotiveFuel, RecipeIo, RecipeOption, ResearchQueue, ResearchStarted, SavedBlueprint, StationBlockPlan, SupplyChain, SupplyNode, WareChoice } from "./types";
import { byName, useNames } from "./names";

// --- REST ---
async function call<T>(url: string, method = "GET", body?: unknown, signal?: AbortSignal): Promise<T> {
  const r = await fetch(url, {
    method, signal,
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body)
  });
  if(!r.ok) throw new Error(`${method} ${url}: ${r.status}`);
  const text = await r.text();
  return (text ? JSON.parse(text) : null) as T;
}

// Der Live-Zustand gehoert dem Server; mitgeschickt waere er nur Ballast.
const stripState = (nodes: SupplyNode[]): SupplyNode[] =>
  nodes.map(({ state: _state, ...n }) => ({ ...n, children: stripState(n.children) }));

const base = "/api/supply-chain";
export const plannerApi = {
  chains: () => call<SupplyChain[]>(base),
  chain: (id: number) => call<SupplyChain>(`${base}/${id}`),
  create: (surface: string, targetItem: string) =>
    call<SupplyChain>(base, "POST", { targetItem, recipeName: "", surface, targetPerMin: null }),
  update: (id: number, data: { targetItem?: string; recipeName?: string; targetPerMin?: number }) =>
    call<unknown>(`${base}/${id}`, "PUT", data),
  remove: (id: number) => call<unknown>(`${base}/${id}`, "DELETE"),
  saveNodes: (id: number, nodes: SupplyNode[]) =>
    call<SupplyChain>(`${base}/${id}/nodes`, "PUT", { nodes: stripState(nodes) }),
  breakdown: (id: number) =>
    call<{ recipeName: string; planned: number; unresolved: string[] }>(`${base}/${id}/breakdown`, "POST"),
  buildList: (surface: string, chains: number[] | null) =>
    call<BuildListData>(`${base}/build-list?surface=${encodeURIComponent(surface)}`
      + (chains ? `&chains=${chains.join(",")}` : "")),
  recipes: (item: string, surface: string) =>
    call<RecipeOption[]>(`${base}/recipes/${encodeURIComponent(item)}?surface=${encodeURIComponent(surface)}`),
  blueprint: (req: BlueprintRequest, signal?: AbortSignal) => call<StationBlockPlan>(`${base}/blueprint`, "POST", req, signal),
  sendBlueprint: (req: BlueprintRequest, target: "hand" | "library", player?: string, stage?: BlueprintStage) =>
    call<BlueprintSent>(`${base}/blueprint/send`, "POST", { ...req, target, player, stage }),
  savedBlueprints: () => call<SavedBlueprint[]>(`${base}/blueprint/saved`),
  savedBlueprint: (id: number) => call<SavedBlueprint>(`${base}/blueprint/saved/${id}`),
  /** Meldung oder Vollausbau; gespeichert wird, was die Vorschau gerade zeigt. */
  saveBlueprint: (req: BlueprintRequest, kind: SavedBlueprint["kind"], note?: string) =>
    call<{ id: number }>(`${base}/blueprint/saved`, "POST", { ...req, kind, note }),
  removeSavedBlueprint: (id: number) => call<unknown>(`${base}/blueprint/saved/${id}`, "DELETE"),
  sendSavedBlueprint: (id: number, target: "hand" | "library", player?: string) =>
    call<BlueprintSent>(`${base}/blueprint/saved/${id}/send`, "POST", { target, player }),
  researchQueue: () => call<ResearchQueue>("/api/research/queue"),
  startResearch: (tech: string) => call<ResearchStarted>("/api/research/start", "POST", { tech }),
  blockTest: () => call<BlockTestAnswer>(`${base}/blueprint/test`),
  startBlockTest: (req: BlueprintRequest, stage?: BlueprintStage) => call<BlockTestAnswer>(`${base}/blueprint/test`, "POST", { ...req, stage }),
  cancelBlockTest: () => call<BlockTestAnswer>(`${base}/blueprint/test`, "DELETE"),
  locomotiveFuel: (surface: string) =>
    call<LocomotiveFuel>(`${base}/locomotive-fuel?surface=${encodeURIComponent(surface)}`),
  setLocomotiveFuel: (item: string | null, count: number) =>
    call<unknown>(`${base}/locomotive-fuel`, "PUT", { item, count }),
  /** `ware` ist der Schlüssel der Station, z. B. `request:water`. */
  rememberChoice: (surface: string, ware: string, choice: WareChoice) =>
    call<unknown>(`${base}/blueprint-choices`, "PUT", { surface, ware, choice }),
  setFlag: (surface: string, item: string, flag: ItemFlag, on: boolean) =>
    call<unknown>(`${base}/flags`, "PUT", { surface, item, flag, on })
};

// --- Gemerkte Blueprints ---
export const SAVED_CHANGED = "fdash-saved-blueprints";
/** Sagt der Liste auf der Seite „Blueprints“, dass ein Eintrag dazugekommen ist. */
export const savedChanged = () => window.dispatchEvent(new Event(SAVED_CHANGED));

// --- Gemerkte Ansicht ---
// useState, das einen Seitenneustart ueberlebt. Ein kaputter Eintrag (alte
// Version, von Hand geaendert) darf die Seite nicht lahmlegen.
export function useStored<T>(key: string, initial: T): [T, (v: T | ((prev: T) => T)) => void] {
  const [value, setValue] = useState<T>(() => {
    try {
      const raw = localStorage.getItem(key);
      return raw == null ? initial : JSON.parse(raw) as T;
    } catch { return initial; }
  });
  useEffect(() => {
    try { localStorage.setItem(key, JSON.stringify(value)); } catch { /* Speicher voll oder gesperrt */ }
  }, [key, value]);
  return [value, setValue];
}

// --- Baum ---
export const nodesFromRecipe = (ingredients: RecipeIo[]): SupplyNode[] =>
  ingredients.map(i => ({
    itemName: i.name, itemType: i.type, amountPerCraft: i.amount,
    source: "local", childRecipe: null, origin: "manual", children: []
  }));

/** Ersetzt den Knoten am Pfad; `null` als Ergebnis entfernt ihn. */
export function updateAt(nodes: SupplyNode[], path: number[],
  change: (n: SupplyNode) => SupplyNode | null): SupplyNode[] {
  const [head, ...rest] = path;
  const next: SupplyNode[] = [];
  nodes.forEach((n, i) => {
    const r = i !== head ? n
      : rest.length === 0 ? change(n)
      : { ...n, children: updateAt(n.children, rest, change) };
    if(r) next.push(r);
  });
  return next;
}

// --- Rezepte zum Nachschlagen ---
export interface RecipeInfo { name: string; energy: number; ingredients: RecipeIo[]; products: RecipeIo[] }

const NO_RECIPES: RecipeInfo[] = [];

/** `items` sind alle Waren, `products` nur die, die ein Rezept herstellt. */
export function useRecipeLookup(): { recipe: (name: string) => RecipeInfo | undefined; items: string[]; products: string[]; recipes: RecipeInfo[] } {
  const meta = useGraphMeta();
  const names = useNames();
  const { map, items, products } = useMemo(() => {
    const map = new Map<string, RecipeInfo>();
    const all = new Set<string>(), made = new Set<string>();
    for(const r of meta?.recipes ?? []) {
      map.set(r.name, r);
      for(const p of r.products) { all.add(p.name); made.add(p.name); }
      for(const i of r.ingredients) all.add(i.name);
    }
    return { map, items: [...all].sort(byName), products: [...made].sort(byName) };
    // Mit den Namen aus dem Spiel ändert sich die Reihenfolge.
  }, [meta, names]);
  const recipe = useCallback((name: string) => map.get(name), [map]);
  return { recipe, items, products, recipes: meta?.recipes ?? NO_RECIPES };
}

// --- Zwischenablage ---
// navigator.clipboard gibt es nur auf localhost und ueber https. Das Dashboard
// laeuft aber auch als http://rechner:5000 im Heimnetz, dort hilft der alte Weg.
export async function copyText(text: string): Promise<boolean> {
  try {
    if(navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch { /* nicht erlaubt, dann der alte Weg */ }
  const area = document.createElement("textarea");
  area.value = text;
  area.style.position = "fixed";
  area.style.opacity = "0";
  document.body.appendChild(area);
  area.select();
  try { return document.execCommand("copy"); }
  catch { return false; }
  finally { area.remove(); }
}

// --- Zahlen ---
export function num(v: number): string {
  const digits = v >= 100 ? 0 : v >= 10 ? 1 : 2;
  return v.toLocaleString("de-DE", { maximumFractionDigits: digits });
}
export const count = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;
// Server und Datenbank rechnen pro Minute, der Planner zeigt alles pro Sekunde.
/** Menge pro Minute als Zahl pro Sekunde. Kleine Mengen behalten zwei gültige Stellen, sonst stünde dort 0. */
export function rate(perMin: number): string {
  const v = perMin / 60;
  return v > 0 && v < 1 ? v.toLocaleString("de-DE", { maximumSignificantDigits: 2 }) : num(v);
}
export const perSec = (perMin: number) => `${rate(perMin)}/s`;

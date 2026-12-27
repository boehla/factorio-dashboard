import { useCallback, useEffect, useMemo, useState } from "react";
import { useGraphMeta } from "./graphMeta";
import type { BlockTestAnswer, BlueprintRequest, BlueprintSent, BuildListData, ItemFlag, LocomotiveFuel, RecipeIo, RecipeOption, StationBlockPlan, SupplyChain, SupplyNode } from "./types";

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
  sendBlueprint: (req: BlueprintRequest, target: "hand" | "library", player?: string) =>
    call<BlueprintSent>(`${base}/blueprint/send`, "POST", { ...req, target, player }),
  blockTest: () => call<BlockTestAnswer>(`${base}/blueprint/test`),
  startBlockTest: (req: BlueprintRequest) => call<BlockTestAnswer>(`${base}/blueprint/test`, "POST", req),
  cancelBlockTest: () => call<BlockTestAnswer>(`${base}/blueprint/test`, "DELETE"),
  locomotiveFuel: (surface: string) =>
    call<LocomotiveFuel>(`${base}/locomotive-fuel?surface=${encodeURIComponent(surface)}`),
  setLocomotiveFuel: (item: string | null, count: number) =>
    call<unknown>(`${base}/locomotive-fuel`, "PUT", { item, count }),
  setFlag: (surface: string, item: string, flag: ItemFlag, on: boolean) =>
    call<unknown>(`${base}/flags`, "PUT", { surface, item, flag, on })
};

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

export function useRecipeLookup(): { recipe: (name: string) => RecipeInfo | undefined; items: string[] } {
  const meta = useGraphMeta();
  const { map, items } = useMemo(() => {
    const map = new Map<string, RecipeInfo>();
    const names = new Set<string>();
    for(const r of meta?.recipes ?? []) {
      map.set(r.name, r);
      for(const p of r.products) names.add(p.name);
      for(const i of r.ingredients) names.add(i.name);
    }
    return { map, items: [...names].sort() };
  }, [meta]);
  const recipe = useCallback((name: string) => map.get(name), [map]);
  return { recipe, items };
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
export const perMin = (v: number) => `${num(v)}/min`;

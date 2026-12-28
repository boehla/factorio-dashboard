import { useSyncExternalStore } from "react";

// Die Namen, die im Spiel stehen („Antimony (grade 4)“ statt sb-grade-04).
// Gerechnet wird ueberall mit den internen Namen, uebersetzt wird erst beim
// Anzeigen. Solange /api/names nicht da ist oder ein Name fehlt, steht der
// interne da.
interface GameNames {
  ready: boolean;
  items: Record<string, string>;
  buildings: Record<string, string>;
  recipes: Record<string, string>;
  technologies: Record<string, string>;
}

let names: GameNames | null = null;
let started = false;
const listeners = new Set<() => void>();

function load() {
  // Direkt nach dem Start kennt der Server die Prototypen noch nicht.
  const again = () => setTimeout(load, 5000);
  fetch("/api/names").then(r => {
    // Ein aelterer Server kennt die Namen nicht.
    if(r.status === 404) return;
    return r.json().then((n: GameNames) => {
      if(!n.ready) { again(); return; }
      names = n;
      listeners.forEach(l => l());
    });
  }).catch(again);
}

function subscribe(changed: () => void) {
  if(!started) { started = true; load(); }
  listeners.add(changed);
  return () => { listeners.delete(changed); };
}

/** Zeichnet neu, sobald die Namen da sind. Reicht einmal ganz oben, sonst nur als Abhaengigkeit fuer useMemo. */
export const useNames = () => useSyncExternalStore(subscribe, () => names);

/** Item oder Fluid. */
export const itemName = (id: string) => names?.items[id] ?? names?.buildings[id] ?? id;
export const buildingName = (id: string) => names?.buildings[id] ?? itemName(id);
export const recipeName = (id: string) => names?.recipes[id] ?? id;
export const techName = (id: string) => names?.technologies[id] ?? id;

/** Uebersetzt Items in einem Satz vom Server. Was in eckigen Klammern steht, sind Icons und bleibt. */
export const translated = (text: string) =>
  text.replace(/\[[^\]]*\]|[\p{L}\p{N}_-]+/gu, word => word[0] === "[" ? word : itemName(word));

// --- Sortieren und Suchen ---
const order = new Intl.Collator("en", { numeric: true, sensitivity: "base" });
export const byName = (a: string, b: string) => order.compare(itemName(a), itemName(b)) || order.compare(a, b);
/** Kuerzere Namen zuerst: wer "iron plate" tippt, meint selten die 40 Varianten. */
export const byLength = (of: (id: string) => string) => (a: string, b: string) =>
  of(a).length - of(b).length || order.compare(of(a), of(b)) || order.compare(a, b);

// "iron plate" soll "iron-plate" finden und "antimony grade 4" auch
// "Antimony (grade 4)": alles ausser Buchstaben und Ziffern zaehlt als Leerzeichen.
const plain = (s: string) => s.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, " ").trim();

/** Sagt der interne Name mehr als der aus dem Spiel? Bei "Iron plate" und iron-plate nicht. */
export const differs = (id: string, name: string) => plain(id) !== plain(name);
/** Beide Namen, fuer Tooltips und Auswahlfelder. */
export const bothNames = (id: string, of: (id: string) => string = itemName) => differs(id, of(id)) ? `${of(id)} · ${id}` : of(id);

// Leerer Query passt auf alles, damit Aufrufer nicht extra pruefen muessen.
const matches = (id: string, name: string, query: string) => {
  const q = plain(query);
  return q === "" || plain(id).includes(q) || plain(name).includes(q);
};
export const itemMatches = (id: string, query: string) => matches(id, itemName(id), query);
export const recipeMatches = (id: string, query: string) => matches(id, recipeName(id), query);
/** Faengt der Name mit dem Gesuchten an? */
export const itemStarts = (id: string, query: string) => plain(itemName(id)).startsWith(plain(query)) || plain(id).startsWith(plain(query));

import { useCallback, useEffect, useRef, useState } from "react";
import type { ChainSummary, SupplyChain, SupplyNode } from "../../lib/types";
import { nodesFromRecipe, plannerApi, type RecipeInfo } from "../../lib/planner";
import { ItemIcon } from "../ItemIcon";
import { BlueprintButton } from "./BlueprintDialog";
import { ItemPicker } from "./ItemPicker";
import { RecipePicker } from "./RecipePicker";
import { nodeId, Rows } from "./ChainTree";
import { bothNames, itemName, recipeName } from "../../lib/names";
import { GameName } from "../GameName";

const DONE: Record<string, string> = {
  train: "Ziel ist am Zug", onsite: "Ziel ist on-site", running: "Ziel läuft, aber nicht am Zug"
};

function findPath(nodes: SupplyNode[], item: string, base: number[] = []): string | null {
  for(let i = 0; i < nodes.length; i++) {
    const n = nodes[i], path = [...base, i];
    // Ein Verweis hilft nicht weiter, gesucht ist die Stelle mit dem Rezept.
    if(n.itemName === item && n.state?.status !== "ref") return path.join(".");
    const deeper = findPath(n.children, item, path);
    if(deeper !== null) return deeper;
  }
  return null;
}

// Gespeichert ist das Ziel pro Minute, im Feld steht es pro Sekunde.
const rateText = (perMin: number | null) => perMin == null ? "" : parseFloat((perMin / 60).toPrecision(6)).toString().replace(".", ",");

export interface Focus { chain: number; item: string; nonce: number }

export function ChainCard({ chain, summary, surface, items, recipe, expanded, hidePresent, canBreakdown, revision, focus,
  onExpand, onChanged, onUpdate, onDelete, onOnSite, onError }:
  { chain: SupplyChain; summary?: ChainSummary; surface: string; items: string[];
    recipe: (name: string) => RecipeInfo | undefined; expanded: boolean; hidePresent: boolean; canBreakdown: boolean;
    revision: number; focus: Focus | null; onExpand: (open: boolean) => void; onChanged: () => void;
    onUpdate: (data: { targetItem?: string; recipeName?: string; targetPerMin?: number }) => Promise<void>;
    onDelete: () => void; onOnSite: (item: string) => void; onError: (text: string) => void }) {
  const [nodes, setNodes] = useState<SupplyNode[] | null>(null);
  const [toggled, setToggled] = useState<Record<string, boolean>>({});
  const [allOpen, setAllOpen] = useState<boolean | null>(null);
  const [rate, setRate] = useState(rateText(chain.targetPerMin));
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState<string | null>(null);
  const [confirmDelete, setConfirmDelete] = useState(false);
  const id = chain.id;

  // Speichern laeuft als Kette: der Endpoint ersetzt den ganzen Baum, zwei
  // ueberholende Anfragen wuerden sonst den aelteren Stand gewinnen lassen.
  // `edits` zaehlt lokale Aenderungen; eine Antwort zu einem aelteren Stand
  // wird verworfen, statt eine neuere Eingabe zu ueberschreiben.
  const latest = useRef<SupplyNode[]>([]);
  const queue = useRef<Promise<unknown>>(Promise.resolve());
  const edits = useRef(0);
  const pending = useRef(0);

  const show = useCallback((n: SupplyNode[]) => { latest.current = n; setNodes(n); }, []);

  const save = useCallback((next: SupplyNode[]) => {
    const mine = ++edits.current;
    pending.current++;
    show(next);
    queue.current = queue.current.then(async () => {
      try {
        const saved = await plannerApi.saveNodes(id, next);
        if(mine === edits.current) show(saved.nodes);
      } catch {
        onError("Änderung konnte nicht gespeichert werden.");
      } finally {
        pending.current--;
        onChanged();
      }
    });
    return queue.current;
  }, [id, onChanged, onError, show]);

  useEffect(() => {
    if(!expanded || pending.current > 0) return;
    const mine = edits.current;
    plannerApi.chain(id).then(c => {
      if(mine === edits.current && pending.current === 0) show(c.nodes);
    }).catch(() => { /* naechster Durchlauf versucht es wieder */ });
  }, [id, expanded, revision, show]);

  useEffect(() => { setRate(rateText(chain.targetPerMin)); }, [chain.targetPerMin]);

  const isOpen = useCallback((path: string, n: SupplyNode) => {
    if(n.children.length === 0) return false;
    if(path in toggled) return toggled[path];
    // Was schon da ist, muss niemand mehr aufgeklappt sehen.
    const s = n.state?.status;
    if(s === "train" || s === "onsite" || s === "running" || s === "ignored") return false;
    return allOpen ?? path.split(".").length < 2;
  }, [toggled, allOpen]);

  const jump = useCallback((path: string) => {
    const parts = path === "" ? [] : path.split(".");
    setToggled(t => {
      const next = { ...t };
      for(let i = 1; i < parts.length; i++) next[parts.slice(0, i).join(".")] = true;
      return next;
    });
    // Erst nach dem Aufklappen gibt es das Element.
    setTimeout(() => {
      const el = document.getElementById(nodeId(id, path));
      el?.scrollIntoView({ block: "center", behavior: "smooth" });
      el?.animate([{ backgroundColor: "rgba(234,179,8,.45)" }, { backgroundColor: "transparent" }], 1800);
    }, 50);
  }, [id]);

  const focused = useRef(0);
  useEffect(() => {
    if(!focus || focus.chain !== id || focus.nonce === focused.current || !nodes) return;
    focused.current = focus.nonce;
    jump(focus.item === chain.targetItem ? "" : findPath(nodes, focus.item) ?? "");
  }, [focus, id, nodes, chain.targetItem, jump]);

  const breakdown = async () => {
    setBusy(true); setNote(null);
    try {
      await queue.current;
      const r = await plannerApi.breakdown(id);
      const c = await plannerApi.chain(id);
      edits.current++;
      show(c.nodes);
      // Ohne gewaehltes Rezept hat der Server eines fuer das Ziel ausgesucht.
      if(r.recipeName !== chain.recipeName) await onUpdate({ recipeName: r.recipeName });
      setNote(`${r.planned} Items mit Rezept versehen.`
        + (r.unresolved.length > 0 ? ` Ohne Rezept bleiben: ${r.unresolved.map(itemName).join(", ")}.` : ""));
    } catch {
      onError("Zerlegen ist fehlgeschlagen.");
    } finally {
      setBusy(false);
      onChanged();
    }
  };

  const saveRate = () => {
    // Unveraendert: nicht neu speichern, sonst verschoebe die gerundete Anzeige den Wert.
    if(rate === rateText(chain.targetPerMin)) return;
    const v = rate.trim() === "" ? 0 : parseFloat(rate.replace(",", "."));
    if(!isFinite(v) || v < 0) { setRate(rateText(chain.targetPerMin)); return; }
    const perMin = parseFloat((v * 60).toPrecision(12));
    if(perMin === (chain.targetPerMin ?? 0)) { setRate(rateText(chain.targetPerMin)); return; }
    onUpdate({ targetPerMin: perMin });
  };

  // Erst Rezept oder Item speichern, dann die Zutaten: der Server rechnet den
  // Zustand der Zutaten gegen das Rezept der Chain.
  const setTarget = async (data: { targetItem?: string; recipeName: string }, next: SupplyNode[]) => {
    setToggled({}); setNote(null);
    await onUpdate(data);
    await save(next);
  };

  const btn = "px-2 py-0.5 rounded text-xs border border-panelborder hover:bg-gray-700";
  return (
    <div className="bg-panel border border-panelborder rounded-lg">
      <div id={nodeId(id, "")} className="flex flex-wrap items-center gap-x-2 gap-y-1 px-3 py-2">
        <button className="flex items-center gap-1 text-left" aria-expanded={expanded} onClick={() => onExpand(!expanded)}>
          <span className="text-xs text-gray-500 w-4">{expanded ? "▼" : "▶"}</span>
          <ItemIcon name={chain.targetItem} size={22} />
          <span className="text-sm font-semibold"><GameName id={chain.targetItem} /></span>
        </button>
        {summary && (summary.status === "open"
          ? <span className="text-xs text-gray-400">
              <span className="text-ok">{summary.ready} baubar</span>
              {" · "}{summary.waiting} warten{" · "}{summary.research} brauchen Forschung
              {summary.open > 0 && ` · ${summary.open} ohne Rezept`}
            </span>
          : <span className="text-xs text-ok">{DONE[summary.status]}</span>)}
        <div className="ml-auto flex items-center gap-2">
          <label className="text-xs text-gray-400 flex items-center gap-1">
            Ziel
            <input value={rate} inputMode="decimal" placeholder="–" onChange={e => setRate(e.target.value)}
              onBlur={saveRate} onKeyDown={e => { if(e.key === "Enter") e.currentTarget.blur(); }}
              className="w-16 bg-black/30 border border-panelborder rounded px-1.5 py-0.5 text-right text-gray-100 outline-none focus:border-gray-500" />
            /s
          </label>
          <button className="px-2 py-0.5 rounded text-xs bg-green-800 text-green-100 hover:bg-green-700 disabled:opacity-50"
            disabled={busy || !canBreakdown} onClick={breakdown}
            title={canBreakdown
              ? "Wählt für alle offenen Zutaten Rezepte, bis nur noch Vorhandenes übrig ist. Selbst gewählte Rezepte bleiben."
              : "Erst möglich, wenn alle Spieldaten da sind"}>
            {busy ? "rechnet…" : "Zerlegen"}
          </button>
          {/* In der Bauliste steht nur, was fehlt. Hier geht es auch für ein Ziel, das es schon gibt. */}
          {chain.recipeName && (
            <BlueprintButton key={chain.recipeName} className={`${btn} text-gray-400`} surface={surface} item={chain.targetItem} recipes={[chain.recipeName]} />
          )}
          <button className={`${btn} ${confirmDelete ? "border-crit text-crit" : "text-gray-400"}`}
            onBlur={() => setConfirmDelete(false)}
            onClick={() => confirmDelete ? onDelete() : setConfirmDelete(true)}>
            {confirmDelete ? "wirklich löschen?" : "löschen"}
          </button>
        </div>
      </div>

      {expanded && (
        <div className="px-3 pb-3 pt-2 border-t border-panelborder">
          <div className="flex flex-wrap items-center gap-2 mb-2 text-xs text-gray-400">
            <ItemPicker items={items} label="Item ändern" className={btn}
              onPick={i => setTarget({ targetItem: i, recipeName: "" }, [])} />
            <RecipePicker item={chain.targetItem} surface={surface} current={chain.recipeName || null}
              label={chain.recipeName ? `Rezept: ${bothNames(chain.recipeName, recipeName)}` : "Rezept wählen"} className={btn}
              onPick={r => setTarget({ recipeName: r.name }, nodesFromRecipe(r.ingredients))} />
            <ItemPicker items={items} label="+ Zutat" className={btn} title="Etwas ergänzen, das nicht im Rezept steht"
              onPick={i => save([...latest.current, ...nodesFromRecipe([{ name: i, type: "item", amount: 1 }])])} />
            <span className="ml-auto flex gap-2">
              <button className="hover:text-gray-100" onClick={() => { setToggled({}); setAllOpen(true); }}>alles auf</button>
              <button className="hover:text-gray-100" onClick={() => { setToggled({}); setAllOpen(false); }}>alles zu</button>
            </span>
          </div>
          {note && <div className="text-xs text-gray-300 mb-2">{note}</div>}
          <div className="overflow-x-auto">
            {nodes === null && <div className="text-xs text-gray-500 py-1">lädt…</div>}
            {nodes?.length === 0 && (
              <div className="text-xs text-gray-500 py-1">Noch keine Zutaten. „Zerlegen“ füllt den Baum, oder wähle selbst ein Rezept.</div>
            )}
            {nodes && <Rows nodes={nodes} base={[]} chainId={id} surface={surface} hidePresent={hidePresent}
              isOpen={isOpen} setOpen={(p, o) => setToggled(t => ({ ...t, [p]: o }))} onJump={jump}
              onChange={f => save(f(latest.current))} onOnSite={onOnSite} recipe={recipe} />}
          </div>
        </div>
      )}
    </div>
  );
}

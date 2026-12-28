import { useCallback, useEffect, useState } from "react";
import type { SavedBlueprint } from "../../lib/types";
import { copyText, plannerApi, SAVED_CHANGED } from "../../lib/planner";
import { ItemIcon } from "../ItemIcon";
import { REJECTED, sentText } from "./BlueprintDialog";
import { Section } from "./Section";
import { bothNames, itemName, recipeName } from "../../lib/names";

const day = (utc: string) => new Date(`${utc.replace(" ", "T")}Z`).toLocaleDateString("de-DE", { day: "2-digit", month: "2-digit", year: "2-digit" });

const small = "px-1.5 py-0.5 rounded text-xs border border-panelborder text-gray-400 hover:text-gray-100 hover:bg-gray-700 whitespace-nowrap";

function SavedRow({ s, surface, onPick, onRemoved }:
  { s: SavedBlueprint; surface: string; onPick: (item: string, recipe: string) => void; onRemoved: () => void }) {
  const [message, setMessage] = useState<{ text: string; ok: boolean } | null>(null);
  const [players, setPlayers] = useState<string[]>([]);
  const [confirm, setConfirm] = useState(false);
  const failed = () => setMessage({ text: "Das Dashboard antwortet nicht.", ok: false });
  const send = async (target: "hand" | "library", player?: string) => {
    setMessage(null);
    setPlayers([]);
    try {
      const r = await plannerApi.sendSavedBlueprint(s.id, target, player);
      if(r.result === "ok") setMessage({ text: sentText(r), ok: true });
      else if(r.reason === "choose_player") setPlayers(r.players ?? []);
      else setMessage({ text: REJECTED[r.reason ?? ""] ?? "Das Senden hat nicht geklappt.", ok: false });
    } catch { failed(); }
  };
  const copy = async () => {
    try {
      const text = (await plannerApi.savedBlueprint(s.id)).blueprint;
      const ok = !!text && await copyText(text);
      setMessage({ ok, text: ok ? "Kopiert. Im Spiel über „String importieren“ einfügen." : "Der Browser erlaubt das Kopieren hier nicht." });
    } catch { failed(); }
  };
  const remove = async () => {
    try {
      await plannerApi.removeSavedBlueprint(s.id);
      onRemoved();
    } catch { failed(); }
  };
  return (
    <div className="px-3 py-1.5 text-sm hover:bg-white/5">
      <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
        <button className="flex items-center font-medium hover:underline min-w-0" title={`Block für ${bothNames(s.recipe, recipeName)} öffnen`} onClick={() => onPick(s.item, s.recipe)}>
          <ItemIcon name={s.item} size={20} /><span className="truncate">{itemName(s.item)}</span>
        </button>
        <span className="flex-1 min-w-0 text-xs text-gray-400">
          {s.recipe !== s.item && `${bothNames(s.recipe, recipeName)} · `}
          {s.kind === "expansion" ? `${s.initial} von ${s.machines} Maschinen gesetzt` : s.machines > 0 ? `${s.machines} Maschinen` : "nur Stationen"}
          {s.surface !== surface && ` · ${s.surface}`} · {day(s.createdAt)}
        </span>
        {s.kind === "expansion" && (
          <>
            <button className={small} onClick={() => send("hand")} title="Legt dir den Vollausbau im Spiel in die Hand">In die Hand</button>
            <button className={small} onClick={() => send("library")} title="Schreibt ihn unter „Game blueprints“ in den Eintrag „Dashboard“">Bibliothek</button>
            <button className={small} onClick={copy}>Kopieren</button>
          </>
        )}
        <button className={`${small} ${confirm ? "border-crit text-crit" : ""}`} onBlur={() => setConfirm(false)}
          onClick={() => confirm ? remove() : setConfirm(true)}>
          {confirm ? "wirklich entfernen?" : s.kind === "expansion" ? "erledigt" : "entfernen"}
        </button>
      </div>
      {s.note && <div className="text-xs text-gray-300 whitespace-pre-wrap break-words">{s.note}</div>}
      {players.length > 0 && (
        <div className="flex flex-wrap items-center gap-1.5 text-xs mt-1">
          Für wen?
          {players.map(p => <button key={p} className={small} onClick={() => send("hand", p)}>{p}</button>)}
        </div>
      )}
      {message && <div role="status" className={`text-xs ${message.ok ? "text-ok" : "text-warn"}`}>{message.text}</div>}
    </div>
  );
}

/** Vollausbauten, die noch darüberzulegen sind, und gemeldete Blöcke. */
export function SavedBlueprints({ surface, onPick }: { surface: string; onPick: (item: string, recipe: string) => void }) {
  const [list, setList] = useState<SavedBlueprint[]>([]);
  // Ein älterer Server kennt die Liste nicht, dann bleibt sie weg.
  const load = useCallback(() => { plannerApi.savedBlueprints().then(setList).catch(() => { }); }, []);
  useEffect(() => {
    load();
    window.addEventListener(SAVED_CHANGED, load);
    return () => window.removeEventListener(SAVED_CHANGED, load);
  }, [load]);
  const rows = (kind: SavedBlueprint["kind"]) => list.filter(s => s.kind === kind)
    .map(s => <SavedRow key={s.id} s={s} surface={surface} onPick={onPick} onRemoved={load} />);
  const expansions = rows("expansion"), reports = rows("report");
  return (
    <>
      <Section id="expansions" title="Vollausbau noch offen" count={expansions.length} color="text-warn"
        hint="genau über den ersten Ausbau legen, Züge sind keine dabei">
        {expansions}
      </Section>
      <Section id="reports" title="Gemeldete Blöcke" count={reports.length} color="text-gray-200" defaultOpen={false}
        hint="hier soll der Generator besser werden">
        {reports}
      </Section>
    </>
  );
}

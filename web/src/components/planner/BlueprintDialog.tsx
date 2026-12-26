import { useEffect, useRef, useState } from "react";
import type { BlockStation, BlueprintRequest, BlueprintSent, ByproductMode, ProductionPlan, StationBlockPlan, WareFlow } from "../../lib/types";
import { siWatts } from "../../lib/format";
import { copyText, count, perMin, plannerApi, useStored } from "../../lib/planner";
import { ItemIcon } from "../ItemIcon";
import { RichText } from "../RichText";
import { BlueprintPreview } from "./BlueprintPreview";
import { Popover } from "./Popover";

const NO_TRAIN: Record<string, string> = {
  delivery: "ohne Zug",
  no_supplier: "noch keine Lieferstation, daher ohne Zug",
  long_train: "die Züge dieser Ware sind länger als 1 Lok + 1 Waggon, daher ohne Zug"
};

const REJECTED: Record<string, string> = {
  no_player: "Gerade spielt niemand auf dem Server.",
  player_offline: "Dieser Spieler ist nicht mehr online.",
  no_space: "Hand und Inventar sind voll.",
  no_slot: "Lege einmal einen beliebigen Blueprint unter „Game blueprints“ ab und nenne ihn „Dashboard“. Danach füllt ihn dieser Knopf.",
  import_failed: "Das Spiel hat den Blueprint nicht angenommen.",
  mod_too_old: "Dafür braucht der Server den Mod fdash-exporter ab Version 0.5.0.",
  no_rcon: "Dafür muss im Dashboard RCON eingerichtet sein.",
  game_offline: "Der Spielserver antwortet nicht."
};

const FAILED: Record<string, string> = {
  old_mod: "Für die Maschinen braucht der Server den Mod fdash-exporter ab Version 0.6.0.",
  no_building: "Für dieses Rezept ist kein passendes Gebäude bekannt.",
  heat: "Dieses Gebäude läuft mit Hitze, das kann der Generator nicht.",
  no_fuel: "Für dieses Gebäude ist kein passender Brennstoff bekannt.",
  special_pipes: "Dieses Gebäude hat Anschlüsse, an die kein normales Rohr passt.",
  too_many_solids: "Das Rezept hat zu viele feste Waren. An einer Reihe haben höchstens vier Belts Platz.",
  inserter_limit: "An eine Maschine passen nicht genug Inserter für diese Mengen.",
  too_many_stations: "Der Block bräuchte mehr Stationen, als in die Zelle passen.",
  belt_limit: "Die Mengen sind zu groß für die Belts an einer Reihe.",
  fluid_limit: "Durch die Pumpe einer Fluid-Station geht nicht so viel.",
  no_space: "Der Platz im Block reicht nicht.",
  no_route: "Belts und Rohre kommen nicht aneinander vorbei.",
  timeout: "In der vorgesehenen Zeit war keine Lösung zu finden."
};

const failedText = (p: ProductionPlan) => p.failure === "missing_station"
  ? `Ohne die Station für ${p.failureItem} fehlt der Anfang des Belts. Nimm sie mit, auch wenn es vor Ort entsteht.`
  : FAILED[p.failure ?? ""] ?? "Das geht sich nicht aus.";

function modeText(mode: ByproductMode, fluid: boolean): string {
  if(mode === "block") return "Zug holt es, voll = Stillstand";
  if(mode === "overflow") return fluid ? "Zug, Überschuss ablassen" : "Zug, Überschuss verbrennen";
  return fluid ? "Alles ablassen, keine Station" : "Alles verbrennen, keine Station";
}

function sentText(s: BlueprintSent): string {
  if(s.where === "hand") return `${s.player} hat den Blueprint in der Hand.`;
  if(s.where === "inventory") return `Der Blueprint liegt im Inventar von ${s.player}.`;
  return `Liegt in der Bibliothek als „${s.label}“${s.replaced ? `, ersetzt „${s.replaced}“` : ""}.`;
}

// Ohne das Rollensignal: das steht schon als "liefert" / "nimmt ab" davor.
const shortName = (name: string) => name.replace(/\[virtual-signal=signal-(input|output)\]/, "");

function StationRow({ s, flow, trains, onInclude, onName, onMode }:
  { s: BlockStation; flow?: WareFlow; trains: boolean; onInclude: (on: boolean) => void; onName: (name: string) => void;
    onMode: (mode: ByproductMode) => void }) {
  const note = s.onSite && !s.included && s.role === "request" ? (flow?.type === "fluid" ? "entsteht vor Ort, Rohr bleibt offen" : "entsteht vor Ort")
    : s.included && trains && s.noTrain ? NO_TRAIN[s.noTrain]
    : s.train ? (s.stops > 1 ? `${s.stops} Stationen mit Zug` : "mit Zug") : null;
  return (
    <div className={`py-0.5 ${s.included || flow?.byproduct ? "" : "opacity-50"}`}>
      <div className="flex flex-wrap sm:flex-nowrap items-center gap-x-2">
        <label className="flex items-center gap-2 basis-full sm:basis-0 grow min-w-0">
          {/* Mit Maschinen steht fest, was der Block liefert; über Nebenprodukte entscheidet die Auswahl darunter. */}
          <input type="checkbox" checked={s.included} disabled={flow?.role === "deliver"} onChange={e => onInclude(e.target.checked)} />
          <span className={`text-xs w-16 shrink-0 ${s.role === "deliver" ? "text-ok" : "text-gray-400"}`}>
            {s.role === "deliver" ? "liefert" : "nimmt ab"}
          </span>
          <ItemIcon name={s.item} size={20} />
          <span className="truncate" title={s.item}>{s.item}</span>
          {flow && <span className="text-xs text-gray-400 whitespace-nowrap">{perMin(flow.perMin)}{flow.fuel && s.role === "request" && ", Brennstoff"}</span>}
          {s.minTemperature != null && <span className="text-xs text-gray-400 whitespace-nowrap">{s.role === "request" && "ab "}{s.minTemperature} °C</span>}
        </label>
        {s.choices.length > 1 ? (
          <select value={s.station} onChange={e => onName(e.target.value)} disabled={!s.included}
            title="Unter diesen Namen läuft die Ware in deinem Netz"
            className="ml-5 sm:ml-0 bg-gray-800 border border-panelborder rounded px-1 py-0.5 text-xs max-w-48">
            {s.choices.map(c => (
              <option key={c.name} value={c.name}>{shortName(c.name)} ({count(c.trains, "Zug", "Züge")})</option>
            ))}
          </select>
        ) : (
          <span className="ml-5 sm:ml-0 text-xs text-gray-400 whitespace-nowrap" title={s.station}><RichText text={s.station} /></span>
        )}
        <span className="text-xs text-gray-400 flex-1 sm:flex-none sm:w-44">{note}</span>
      </div>
      {flow?.byproduct && flow.mode && (
        <label className="flex items-center gap-2 ml-5 sm:ml-[5.75rem] mt-0.5 text-xs text-gray-400">
          Nebenprodukt
          <select value={flow.mode} onChange={e => onMode(e.target.value as ByproductMode)} disabled={flow.modes.length < 2}
            title={flow.modes.length < 2 ? "Dafür gibt es keinen Abfluss, der Zug muss es holen" : undefined}
            className="bg-gray-800 border border-panelborder rounded px-1 py-0.5 text-gray-100 min-w-0">
            {flow.modes.map(m => <option key={m} value={m}>{modeText(m, flow.type === "fluid")}</option>)}
          </select>
        </label>
      )}
    </div>
  );
}

function BlueprintDialog({ anchor, surface, item, recipes, onClose }:
  { anchor: HTMLElement; surface: string; item: string; recipes: string[]; onClose: () => void }) {
  const [trains, setTrains] = useStored("fdash-planner-blueprint-trains", true);
  const [preview, setPreview] = useStored("fdash-planner-blueprint-preview", false);
  const [full, setFull] = useStored("fdash-planner-blueprint-full", true);
  const [machines, setMachines] = useStored("fdash-planner-blueprint-machines", 4);
  const [building, setBuilding] = useState<string | undefined>();
  const [byproducts, setByproducts] = useState<Record<string, ByproductMode>>({});
  const [recipe, setRecipe] = useState(recipes[0]);
  const [include, setInclude] = useState<Record<string, boolean>>({});
  const [names, setNames] = useState<Record<string, string>>({});
  const [plan, setPlan] = useState<StationBlockPlan | null>(null);
  const [busy, setBusy] = useState(true);
  const [message, setMessage] = useState<{ text: string; ok: boolean } | null>(null);
  const [players, setPlayers] = useState<string[]>([]);

  const request: BlueprintRequest = {
    surface, recipe, item, trains, include, names, byproducts, building, machines: full ? machines : 0
  };
  const requestKey = JSON.stringify(request);
  useEffect(() => {
    let live = true;
    const abort = new AbortController();
    setBusy(true);
    setMessage(null);
    setPlayers([]);
    // Beim Tippen der Maschinenzahl nicht jede Zwischenstufe rechnen lassen.
    const timer = setTimeout(() => {
      plannerApi.blueprint(JSON.parse(requestKey), abort.signal)
        .then(p => { if(live) setPlan(p); })
        .catch(() => { if(live) setMessage({ text: "Der Blueprint konnte nicht erzeugt werden.", ok: false }); })
        .finally(() => { if(live) setBusy(false); });
    }, 250);
    // Der Server hört dann auch auf zu rechnen.
    return () => { live = false; clearTimeout(timer); abort.abort(); };
  }, [requestKey]);

  const copy = async () => {
    if(!plan?.blueprint) return;
    const ok = await copyText(plan.blueprint);
    setMessage({ ok, text: ok
      ? "Kopiert. Im Spiel über „String importieren“ einfügen."
      : "Der Browser erlaubt das Kopieren hier nicht." });
  };
  const send = async (target: "hand" | "library", player?: string) => {
    setBusy(true);
    setMessage(null);
    setPlayers([]);
    try {
      const r = await plannerApi.sendBlueprint(request, target, player);
      if(r.result === "ok") setMessage({ text: sentText(r), ok: true });
      else if(r.reason === "choose_player") setPlayers(r.players ?? []);
      else setMessage({ text: REJECTED[r.reason ?? ""] ?? "Das Senden hat nicht geklappt.", ok: false });
    } catch {
      setMessage({ text: "Das Dashboard antwortet nicht.", ok: false });
    }
    setBusy(false);
  };

  const used = plan?.stations.reduce((n, s) => n + (s.included ? s.stops : 0), 0) ?? 0;
  const production = full ? plan?.production : null;
  const chosen = production?.buildings.find(b => b.name === production.building);
  const flowOf = (s: BlockStation) => production?.flows.find(f => f.role === s.role && f.item === s.item);
  const button = "px-2 py-1 rounded text-sm border border-panelborder hover:bg-gray-700 disabled:opacity-40 disabled:hover:bg-transparent";
  const blocked = busy || !plan?.blueprint;
  return (
    <Popover anchor={anchor} onClose={onClose} className="p-3 w-[42rem] max-w-[calc(100vw-1rem)] max-h-[calc(100vh-1rem)] overflow-auto text-sm">
      <div className="flex items-center gap-2 mb-2">
        <ItemIcon name={item} size={24} />
        <span className="font-bold flex-1 min-w-0 truncate">Block für {item}</span>
        {recipes.length > 1 && (
          <select value={recipe} onChange={e => { setRecipe(e.target.value); setInclude({}); setNames({}); setBuilding(undefined); setByproducts({}); }}
            aria-label="Rezept" className="bg-gray-800 border border-panelborder rounded px-1 py-0.5 text-xs">
            {recipes.map(r => <option key={r}>{r}</option>)}
          </select>
        )}
        <button className="text-gray-400 hover:text-gray-100 px-1" aria-label="Schließen" onClick={onClose}>✕</button>
      </div>

      {plan && !plan.trainDataKnown && (
        <div className="text-xs px-2 py-1.5 mb-2 rounded border border-warn/40 bg-warn/10">
          Der Mod meldet noch keine Zugfahrpläne (ab Version 0.5.0, nach dem Start dauert es kurz). Die Stationsnamen
          folgen deshalb nur dem üblichen Schema. Prüfe sie vor dem Bauen.
        </div>
      )}
      <div className="flex flex-wrap items-center gap-x-3 gap-y-1 mb-2">
        <label className="flex items-center gap-2">
          <input type="checkbox" checked={full} onChange={e => setFull(e.target.checked)} />
          Maschinen einplanen
        </label>
        {full && (
          <input type="number" min={1} max={200} value={machines} aria-label="Anzahl Maschinen"
            onChange={e => setMachines(Math.min(200, Math.max(1, Math.round(Number(e.target.value)) || 1)))}
            className="w-16 bg-gray-800 border border-panelborder rounded px-1.5 py-0.5" />
        )}
        {production && production.buildings.length > 0 && (
          <select value={production.building} onChange={e => setBuilding(e.target.value)} aria-label="Gebäude"
            className="bg-gray-800 border border-panelborder rounded px-1 py-0.5 text-xs max-w-64">
            {production.buildings.map(b => (
              <option key={b.name} value={b.name}>{b.name}{b.buildable ? "" : " (noch nicht erforscht)"}</option>
            ))}
          </select>
        )}
        {production?.ok && !busy && (
          <span className="text-xs text-gray-400">
            {count(production.rows, "Reihe", "Reihen")}{production.powerW > 0 && `, ${siWatts(production.powerW)}`}
            {production.load < 1 && `, Auslastung ${Math.round(production.load * 100)} %, sonst kommen Inserter oder Belt nicht nach`}
            {chosen?.module && `, je ${chosen.moduleCount} × ${chosen.module}`}
          </span>
        )}
      </div>
      <div className={`${preview ? "max-h-48" : "max-h-80"} overflow-auto`}>
        {plan?.stations.map(s => (
          <StationRow key={s.key} s={s} flow={flowOf(s)} trains={trains}
            onMode={mode => setByproducts(v => ({ ...v, [s.item]: mode }))}
            onInclude={on => setInclude(v => ({ ...v, [s.key]: on }))}
            onName={name => setNames(v => ({ ...v, [s.key]: name }))} />
        ))}
        {!plan && busy && <div className="text-gray-400 py-2">Wird erzeugt …</div>}
      </div>

      <div className="flex flex-wrap items-center gap-x-4 gap-y-1 mt-2">
        <label className="flex items-center gap-2">
          <input type="checkbox" checked={trains} onChange={e => setTrains(e.target.checked)} />
          Züge mitnehmen
        </label>
        <label className="flex items-center gap-2">
          <input type="checkbox" checked={preview} onChange={e => setPreview(e.target.checked)} />
          Ansicht zeigen
        </label>
        {plan?.blueprint && <span className="text-xs text-gray-400">
          {count(used, "Station", "Stationen")}, {count(plan.trains, "Zug", "Züge")}
        </span>}
      </div>
      {preview && plan?.blueprint && <div className="mt-2"><BlueprintPreview text={plan.blueprint} machine={chosen} /></div>}
      {production && !production.ok && !busy && (
        <div className="text-warn mt-1 flex flex-wrap items-center gap-2">
          <span>
            {failedText(production)}
            {production.fits == null && " Ohne Maschinen bekommst du die Stationen und zeichnest den Rest selbst."}
          </span>
          {production.fits != null && (
            <button className={button} onClick={() => setMachines(production.fits!)}>
              {count(production.fits, "Maschine geht", "Maschinen gehen")}
            </button>
          )}
        </div>
      )}
      {plan?.error && plan.error !== "no_layout" && (
        <div className="text-warn mt-1">
          {plan.error === "too_many_stations"
            ? `${used} Stationen sind zu viele, in einen Block passen ${plan.maxStations}. Wähle einige ab.`
            : "Wähle mindestens eine Station aus."}
        </div>
      )}
      <p className="text-xs text-gray-400 mt-1">
        Rastet in einer 128×128-Zelle mit fertigem Gleisring ein.
        {full ? " Links neben den Reihen bleibt Platz für weitere Maschinen." : " Maschinen, Belts und Rohre baust du selbst dazu."}
      </p>

      <div className="flex flex-wrap items-center gap-2 mt-3">
        <button className={button} disabled={blocked} onClick={copy}>String kopieren</button>
        <button className={button} disabled={blocked} onClick={() => send("hand")}
          title="Legt dir den Blueprint im Spiel in die Hand">In die Hand</button>
        <button className={button} disabled={blocked} onClick={() => send("library")}
          title="Schreibt ihn unter „Game blueprints“ in den Eintrag „Dashboard“">In die Bibliothek</button>
        {players.length > 0 && (
          <span className="flex flex-wrap items-center gap-1.5">
            Für wen?
            {players.map(p => <button key={p} className={button} onClick={() => send("hand", p)}>{p}</button>)}
          </span>
        )}
      </div>
      {message && <div role="status" className={`mt-2 ${message.ok ? "text-ok" : "text-warn"}`}>{message.text}</div>}
    </Popover>
  );
}

export function BlueprintButton({ surface, item, recipes, className }:
  { surface: string; item: string; recipes: string[]; className: string }) {
  const ref = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  return (
    <>
      <button ref={ref} className={className} title="Stationen, Züge und Maschinen als Blueprint" onClick={() => setOpen(o => !o)}>
        Blueprint
      </button>
      {open && ref.current && (
        <BlueprintDialog anchor={ref.current} surface={surface} item={item} recipes={recipes} onClose={() => setOpen(false)} />
      )}
    </>
  );
}

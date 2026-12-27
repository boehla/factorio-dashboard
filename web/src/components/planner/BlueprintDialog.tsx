import { useEffect, useRef, useState } from "react";
import type { BlockStation, BlueprintRequest, BlueprintSent, ByproductMode, IngredientSource, LocomotiveFuel, ProductionPlan, StationBlockPlan, WareFlow } from "../../lib/types";
import { siWatts } from "../../lib/format";
import { copyText, count, perMin, plannerApi, useStored } from "../../lib/planner";
import { ItemIcon } from "../ItemIcon";
import { RichText } from "../RichText";
import { BlockTestPanel, testUnavailable, useBlockTest } from "./BlockTest";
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
  too_many_solids: "Das Rezept hat zu viele feste Waren. Mehr als zwei feste Produkte und viele Zutaten zugleich passen nicht an eine Reihe.",
  inserter_limit: "An eine Maschine passen nicht genug Inserter für diese Mengen.",
  too_many_stations: "Der Block bräuchte mehr Stationen, als in die Zelle passen.",
  belt_limit: "Die Mengen sind zu groß für die Belts an einer Reihe.",
  fluid_limit: "Durch die Pumpe einer Fluid-Station geht nicht so viel.",
  no_space: "Der Platz im Block reicht nicht.",
  no_route: "Belts und Rohre kommen nicht aneinander vorbei.",
  open_sides: "Die Rohranschlüsse liegen für dicht gestellte Reihen ungünstig. In einer einzelnen Zelle geht es vielleicht.",
  timeout: "In der vorgesehenen Zeit war keine Lösung zu finden."
};

// Breite × Höhe in Zellen
const SIZES: { wide: number; high: number; label: string }[] = [
  { wide: 1, high: 1, label: "1×1 Zelle" },
  { wide: 1, high: 2, label: "1×2 (übereinander)" },
  { wide: 2, high: 1, label: "2×1 (nebeneinander)" },
  { wide: 2, high: 2, label: "2×2" }
];

const failedText = (p: ProductionPlan) => p.failure === "missing_station"
  ? `Ohne die Station für ${p.failureItem} fehlt der Anfang des Belts. Nimm sie mit, auch wenn es vor Ort entsteht.`
  : FAILED[p.failure ?? ""] ?? "Das geht sich nicht aus.";

function modeText(mode: ByproductMode, fluid: boolean): string {
  if(mode === "block") return "Zug holt es, voll = Stillstand";
  if(mode === "overflow") return fluid ? "Zug, Überschuss ablassen" : "Zug, Überschuss verbrennen";
  return fluid ? "Alles ablassen, keine Station" : "Alles verbrennen, keine Station";
}

const SOURCES: Record<IngredientSource, string> = {
  station: "Zug bringt es",
  make: "Der Block stellt es selbst her",
  open: "Rohr bleibt offen, du schließt an"
};

function sentText(s: BlueprintSent): string {
  if(s.where === "hand") return `${s.player} hat den Blueprint in der Hand.`;
  if(s.where === "inventory") return `Der Blueprint liegt im Inventar von ${s.player}.`;
  return `Liegt in der Bibliothek als „${s.label}“${s.replaced ? `, ersetzt „${s.replaced}“` : ""}.`;
}

// Ohne das Rollensignal: das steht schon als "liefert" / "nimmt ab" davor.
const shortName = (name: string) => name.replace(/\[virtual-signal=signal-(input|output)\]/, "");

function StationRow({ s, flow, trains, onInclude, onName, onMode, onSource }:
  { s: BlockStation; flow?: WareFlow; trains: boolean; onInclude: (on: boolean) => void; onName: (name: string) => void;
    onMode: (mode: ByproductMode) => void; onSource: (source: IngredientSource) => void }) {
  const note = flow?.source === "make" ? "entsteht im Block"
    : s.onSite && !s.included && s.role === "request" ? (flow?.type === "fluid" ? "entsteht vor Ort, Rohr bleibt offen" : "entsteht vor Ort")
    : s.included && trains && s.noTrain ? NO_TRAIN[s.noTrain]
    : s.train ? (s.stops > 1 ? `${s.stops} Stationen mit Zug` : "mit Zug") : null;
  return (
    <div className={`py-0.5 ${s.included || flow?.byproduct || flow?.source === "make" ? "" : "opacity-50"}`}>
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
      {flow?.source && flow.sources.includes("make") && (
        <label className="flex items-center gap-2 ml-5 sm:ml-[5.75rem] mt-0.5 text-xs text-gray-400">
          Herkunft
          <select value={flow.source} onChange={e => onSource(e.target.value as IngredientSource)}
            className="bg-gray-800 border border-panelborder rounded px-1 py-0.5 text-gray-100 min-w-0">
            {flow.sources.map(o => <option key={o} value={o}>{SOURCES[o]}</option>)}
          </select>
        </label>
      )}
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

/** Womit neue Loks losfahren. Der Server merkt es sich für alle Blueprints. */
function FuelSetting({ fuel, onChange }: { fuel: LocomotiveFuel; onChange: (item: string | null, count: number) => void }) {
  const [text, setText] = useState(String(fuel.count));
  useEffect(() => setText(String(fuel.count)), [fuel.count]);
  const name = fuel.item ?? fuel.usual;
  const max = fuel.choices.find(c => c.name === name)?.max;
  const commit = () => {
    const wanted = Math.round(Number(text));
    const count = Number.isFinite(wanted) ? Math.min(Math.max(0, wanted), max || 10000) : fuel.count;
    setText(String(count));
    if(count !== fuel.count) onChange(fuel.item, count);
  };
  return (
    <div className="flex flex-wrap items-center gap-2 mt-1 text-xs text-gray-400">
      <span>Treibstoff je Lok</span>
      {name && <ItemIcon name={name} size={18} />}
      <select value={fuel.item ?? ""} onChange={e => onChange(e.target.value || null, fuel.count)} aria-label="Treibstoff der Loks"
        className="bg-gray-800 border border-panelborder rounded px-1 py-0.5 text-gray-100 max-w-60">
        <option value="">wie deine Züge{fuel.usual ? ` (${fuel.usual})` : ""}</option>
        {fuel.choices.map(c => <option key={c.name} value={c.name}>{c.name}</option>)}
      </select>
      <input type="number" min={0} max={max} value={text} aria-label="Menge Treibstoff je Lok" onChange={e => setText(e.target.value)}
        onBlur={commit} onKeyDown={e => { if(e.key === "Enter") commit(); }}
        className="w-20 bg-gray-800 border border-panelborder rounded px-1.5 py-0.5 text-gray-100" />
      <span>{max ? `von höchstens ${max}, ` : ""}gilt für alle Blueprints</span>
    </div>
  );
}

function BlueprintDialog({ anchor, surface, item, recipes, onClose }:
  { anchor: HTMLElement; surface: string; item: string; recipes: string[]; onClose: () => void }) {
  const [trains, setTrains] = useStored("fdash-planner-blueprint-trains", true);
  const [preview, setPreview] = useStored("fdash-planner-blueprint-preview", false);
  const [full, setFull] = useStored("fdash-planner-blueprint-full", true);
  const [machines, setMachines] = useStored("fdash-planner-blueprint-machines", 4);
  const [most, setMost] = useStored("fdash-planner-blueprint-most", false);
  const [size, setSize] = useStored("fdash-planner-blueprint-size", "1x1");
  const [fuel, setFuel] = useState<LocomotiveFuel | null>(null);
  const [building, setBuilding] = useState<string | undefined>();
  const [byproducts, setByproducts] = useState<Record<string, ByproductMode>>({});
  const [sources, setSources] = useState<Record<string, IngredientSource>>({});
  const [recipe, setRecipe] = useState(recipes[0]);
  const [include, setInclude] = useState<Record<string, boolean>>({});
  const [names, setNames] = useState<Record<string, string>>({});
  const [plan, setPlan] = useState<StationBlockPlan | null>(null);
  const [busy, setBusy] = useState(true);
  const [message, setMessage] = useState<{ text: string; ok: boolean } | null>(null);
  const [players, setPlayers] = useState<string[]>([]);
  const test = useBlockTest();

  const cells = SIZES.find(s => `${s.wide}x${s.high}` === size) ?? SIZES[0];
  const request: BlueprintRequest = {
    surface, recipe, item, trains, include, names, byproducts, sources, building, machines: full ? machines : 0, most: full && most,
    cellsWide: full ? cells.wide : 1, cellsHigh: full ? cells.high : 1
  };
  const requestKey = JSON.stringify(request);
  // Mit anderem Treibstoff ist es ein anderer Blueprint.
  const fuelKey = fuel && `${fuel.item}|${fuel.count}`;
  useEffect(() => {
    plannerApi.locomotiveFuel(surface).then(setFuel).catch(() => { /* älterer Server: ohne diese Einstellung */ });
  }, [surface]);
  const changeFuel = async (item: string | null, count: number) => {
    try {
      await plannerApi.setLocomotiveFuel(item, count);
      setFuel(await plannerApi.locomotiveFuel(surface));
    } catch {
      setMessage({ text: "Der Treibstoff konnte nicht gespeichert werden.", ok: false });
    }
  };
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
  }, [requestKey, fuelKey]);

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

  const startTest = async () => {
    setMessage(null);
    try {
      await test.start(request);
    } catch {
      setMessage({ text: "Der Test konnte nicht gestartet werden.", ok: false });
    }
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
          <select value={recipe} onChange={e => { setRecipe(e.target.value); setInclude({}); setNames({}); setBuilding(undefined); setByproducts({}); setSources({}); }}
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
          <>
            <input type="number" min={1} max={1000} value={most ? production?.ok ? production.machines : "" : machines} disabled={most}
              aria-label="Anzahl Maschinen"
              onChange={e => setMachines(Math.min(1000, Math.max(1, Math.round(Number(e.target.value)) || 1)))}
              className="w-16 bg-gray-800 border border-panelborder rounded px-1.5 py-0.5 disabled:opacity-60" />
            <label className="flex items-center gap-2">
              <input type="checkbox" checked={most} onChange={e => setMost(e.target.checked)} />
              so viele wie möglich
            </label>
            <select value={size} onChange={e => setSize(e.target.value)} aria-label="Größe des Blocks"
              className="bg-gray-800 border border-panelborder rounded px-1 py-0.5 text-xs">
              {SIZES.map(s => <option key={s.label} value={`${s.wide}x${s.high}`}>{s.label}</option>)}
            </select>
          </>
        )}
        {production && production.buildings.length > 0 && (
          <select value={production.building} onChange={e => setBuilding(e.target.value)} aria-label="Gebäude"
            className="bg-gray-800 border border-panelborder rounded px-1 py-0.5 text-xs max-w-64">
            {production.buildings.map(b => (
              <option key={b.name} value={b.name}>{b.name}{b.buildable ? "" : " (noch nicht erforscht)"}</option>
            ))}
          </select>
        )}
        {busy && plan && <span role="status" className="text-xs text-gray-400">Wird gerechnet{full && cells.wide * cells.high > 1 ? ", das dauert bis zu einer halben Minute" : ""} …</span>}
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
            onSource={source => setSources(v => ({ ...v, [s.item]: source }))}
            onInclude={on => {
              const flow = flowOf(s);
              setInclude(v => ({ ...v, [s.key]: on }));
              if(flow?.source !== undefined && s.role === "request") {
                setSources(v => ({ ...v, [s.item]: on ? "station" : flow.sources[1] ?? "station" }));
              }
            }}
            onName={name => setNames(v => ({ ...v, [s.key]: name }))} />
        ))}
        {!plan && busy && <div className="text-gray-400 py-2">Wird erzeugt …</div>}
      </div>
      {production?.ok && production.site.length > 0 && (
        <div className="flex flex-wrap items-center gap-x-3 gap-y-1 mt-1 text-xs text-gray-400">
          <span>Dafür stehen im Block</span>
          {production.site.map(m => (
            <span key={m.item} className="flex items-center gap-1 whitespace-nowrap" title={`${m.building} macht ${m.item}`}>
              {m.count} × <ItemIcon name={m.building} size={18} />{m.building} für {m.item}
            </span>
          ))}
        </div>
      )}
      {production?.ok && production.rings > 0 && (
        <div className="text-xs text-gray-400">
          So viele Zutaten fahren gemischt auf {production.rings === 1 ? "einem Ring" : `${production.rings} Ringen`}. Jede Auffahrt
          sperrt per Schaltung, sobald genug von ihrer Ware vorbeikommt. Bitte nichts anderes auf den Ring legen, es käme nie wieder herunter.
        </div>
      )}
      {production?.ok && production.starter && (
        <p className="text-xs mt-1">
          Zum Anfahren sind {production.starter.each * production.starter.buildings} × <ItemIcon name={production.starter.item} size={16} /> {production.starter.item} bestellt,
          je {production.starter.each} für {count(production.starter.buildings, production.starter.building, production.starter.building)}. Bauroboter
          bringen sie wie Module, sonst legst du sie selbst hinein. Danach vermehrt es sich von allein.
        </p>
      )}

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
      {trains && fuel && <FuelSetting fuel={fuel} onChange={changeFuel} />}
      {preview && plan?.blueprint && (
        <div className={`mt-2 ${busy ? "opacity-40" : ""}`}>
          <BlueprintPreview text={plan.blueprint} machine={chosen} wide={production?.cellsWide} high={production?.cellsHigh} />
        </div>
      )}
      {production && !production.ok && !busy && (
        <div className="text-warn mt-1 flex flex-wrap items-center gap-2">
          <span>
            {failedText(production)}
            {production.fits == null && " Ohne Maschinen bekommst du die Stationen und zeichnest den Rest selbst."}
          </span>
          {production.fits != null && (
            <button className={button} onClick={() => { setMost(false); setMachines(production.fits!); }}>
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
        {full && cells.wide * cells.high > 1
          ? `Braucht ${cells.wide * cells.high} Zellen mit fertigem Gleisring, die Gleise dazwischen müssen vorher weg. Die Stationen liegen in der Zelle links unten.`
          : "Rastet in einer 128×128-Zelle mit fertigem Gleisring ein."}
        {production?.ok && !production.variant.startsWith("dense") && " Links neben den Reihen bleibt Platz für weitere Maschinen."}
        {!full && " Maschinen, Belts und Rohre baust du selbst dazu."}
      </p>

      <div className="flex flex-wrap items-center gap-2 mt-3">
        <button className={button} disabled={blocked} onClick={copy}>String kopieren</button>
        <button className={button} disabled={blocked} onClick={() => send("hand")}
          title="Legt dir den Blueprint im Spiel in die Hand">In die Hand</button>
        <button className={button} disabled={blocked} onClick={() => send("library")}
          title="Schreibt ihn unter „Game blueprints“ in den Eintrag „Dashboard“">In die Bibliothek</button>
        {full && test.answer && (
          <button className={button} disabled={blocked || !production?.ok || test.running || !!testUnavailable(test.answer)} onClick={startTest}
            title={testUnavailable(test.answer) ?? "Baut den Block in einer eigenen Factorio-Instanz auf und misst ihn. Dein Spielstand bleibt unberührt."}>
            Testen
          </button>
        )}
        {players.length > 0 && (
          <span className="flex flex-wrap items-center gap-1.5">
            Für wen?
            {players.map(p => <button key={p} className={button} onClick={() => send("hand", p)}>{p}</button>)}
          </span>
        )}
      </div>
      {message && <div role="status" className={`mt-2 ${message.ok ? "text-ok" : "text-warn"}`}>{message.text}</div>}
      <BlockTestPanel answer={test.answer} blueprintId={busy ? null : plan?.blueprintId ?? null} onCancel={() => { test.cancel().catch(() => { }); }} />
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

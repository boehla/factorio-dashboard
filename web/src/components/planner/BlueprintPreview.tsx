import { useEffect, useMemo, useRef, useState } from "react";
import { ItemIcon } from "../ItemIcon";
import { RichText } from "../RichText";
import { buildingName, itemName, recipeName } from "../../lib/names";

// Vereinfachte Draufsicht eines Blueprint-Strings. Gezeichnet wird, was wirklich
// im String steht, nicht was der Server zu bauen glaubt: nur so taugt das Bild
// zum Fehlersuchen.

interface Entity {
  entity_number: number;
  name: string;
  position: { x: number; y: number };
  direction?: number;
  orientation?: number;
  station?: string;
  type?: string;
  recipe?: string;
  items?: { id: { name: string }; items: { in_inventory?: { count?: number }[] } }[];
}
interface Blueprint {
  label?: string;
  entities: Entity[];
  wires?: [number, number, number, number][];
  schedules?: { locomotives: number[]; schedule: { group?: string; records: { station: string }[] } }[];
}

// DecompressionStream kennt dasselbe zlib-Format wie das Spiel.
async function decode(text: string): Promise<Blueprint> {
  const bytes = Uint8Array.from(atob(text.slice(1)), c => c.charCodeAt(0));
  const stream = new Blob([bytes]).stream().pipeThrough(new DecompressionStream("deflate"));
  return JSON.parse(await new Response(stream).text()).blueprint;
}

// Gleisenden relativ zur Mitte, je Richtung: aus dem Spiel ausgelesen (LuaEntity.get_rail_end).
const RAILS: Record<string, Record<number, [number, number, number, number]>> = {
  "straight-rail": { 0: [0, -1, 0, 1], 2: [-1, 1, 1, -1], 4: [1, 0, -1, 0], 6: [-1, -1, 1, 1] },
  "half-diagonal-rail": { 0: [1, 2, -1, -2], 2: [-1, 2, 1, -2], 4: [-2, 1, 2, -1], 6: [-2, -1, 2, 1] },
  "curved-rail-a": {
    0: [0, 2, -1, -3], 2: [0, 2, 1, -3], 4: [-2, 0, 3, -1], 6: [-2, 0, 3, 1],
    8: [0, -2, 1, 3], 10: [0, -2, -1, 3], 12: [2, 0, -3, 1], 14: [2, 0, -3, -1]
  },
  "curved-rail-b": {
    0: [1, 2, -2, -2], 2: [-1, 2, 2, -2], 4: [-2, 1, 2, -2], 6: [-2, -1, 2, 2],
    8: [-1, -2, 2, 2], 10: [1, -2, -2, 2], 12: [2, -1, -2, 2], 14: [2, 1, -2, -2]
  }
};

interface Kind { label: string; color: string; w: number; h: number; arrow?: boolean; text?: boolean }
/** Ein Gebäude, das herstellt; seine Größe steht nicht im Blueprint. */
export interface PreviewMachine { name: string; width: number; height: number }
const kind = (label: string, color: string, w = 1, h = 1, arrow = false): Kind => ({ label, color, w, h, arrow });
const STOP = kind("Haltestelle", "#ef4444", 2, 2);
const LOCO = kind("Lok", "#f8fafc", 2, 6);
const WAGON = kind("Waggon", "#94a3b8", 2, 6);
const BELT = kind("Belt", "#ca8a04", 1, 1, true);
const UNDER = kind("Unterirdisches Belt", "#854d0e", 1, 1, true);
const PIPE = kind("Rohr", "#3b82f6");
const INSERTER = kind("Inserter", "#4ade80", 1, 1, true);
const COMBINATOR = kind("Combinator", "#fb923c", 1, 2);
const KINDS: Record<string, Kind> = {
  "train-stop": STOP,
  "locomotive": LOCO,
  "cargo-wagon": WAGON,
  "fluid-wagon": { ...WAGON, label: "Tankwaggon", color: "#7dd3fc" },
  "transport-belt": BELT,
  "underground-belt": UNDER,
  "splitter": kind("Splitter", "#ea580c", 2, 1, true),
  "inserter": INSERTER,
  "burner-inserter": INSERTER,
  "fast-inserter": { ...INSERTER, label: "Schneller Inserter", color: "#38bdf8" },
  "long-handed-inserter": { ...INSERTER, label: "Langer Inserter", color: "#f87171" },
  "requester-chest": kind("Anforderungskiste", "#2563eb"),
  "py-burner": { ...kind("Verbrenner", "#b45309", 3, 3), text: true },
  "wpu-mk01": { ...kind("Holzverarbeitung", "#4d7c0f", 6, 6), text: true },
  "py-gas-vent": kind("Entlüftung", "#a78bfa"),
  "py-sinkhole": { ...kind("Schluckloch", "#7c3aed", 3, 3), text: true },
  "py-overflow-valve": kind("Überlaufventil", "#e879f9", 1, 1, true),
  "pipe": PIPE,
  "pipe-to-ground": { ...PIPE, label: "Unterirdisches Rohr", color: "#1d4ed8" },
  "pump": kind("Pumpe", "#22d3ee", 1, 2, true),
  "storage-tank": kind("Tank", "#1e40af", 3, 3),
  "medium-electric-pole": kind("Strommast", "#d946ef"),
  "py-ze": kind("Roboport", "#f472b6", 3, 3),
  "iron-chest": kind("Kiste", "#a16207"),
  "rail-signal": kind("Signal", "#22c55e"),
  "rail-chain-signal": kind("Kettensignal", "#60a5fa"),
  "small-lamp": kind("Lampe", "#fde047"),
  "decider-combinator": COMBINATOR,
  "arithmetic-combinator": COMBINATOR,
  "selector-combinator": COMBINATOR,
  "constant-combinator": { ...COMBINATOR, h: 1 }
};
const OTHER = kind("Sonstiges", "#e2e8f0");
type KindOf = (e: Entity) => Kind;

/** Breite und Hoehe nach der Drehung; Zuege haben statt einer Richtung einen Winkel. */
function size(e: Entity, k: Kind): [number, number] {
  const quarter = e.orientation != null ? Math.round(e.orientation * 4) : Math.round((e.direction ?? 0) / 4);
  return quarter % 2 === 1 ? [k.h, k.w] : [k.w, k.h];
}

function Shape({ e, k }: { e: Entity; k: Kind }) {
  const { x, y } = e.position;
  const rail = RAILS[e.name];
  if(rail) {
    const [ax, ay, bx, by] = rail[(e.direction ?? 0) % (e.name.startsWith("curved") ? 16 : 8)] ?? [0, 0, 0, 0];
    return <line x1={x + ax} y1={y + ay} x2={x + bx} y2={y + by} stroke="#6b7280" strokeWidth={0.7} strokeLinecap="round" />;
  }
  const [w, h] = size(e, k);
  // Ein Inserter zeigt im Blueprint dorthin, wo er greift; der Pfeil soll zeigen, wohin er legt.
  const turn = ((e.direction ?? 0) + (e.name.endsWith("inserter") ? 8 : 0)) * 22.5;
  // Ein Buchstabe ist im Schnitt gut halb so breit wie hoch; lange Namen werden kleiner statt breiter als die Maschine.
  const label = e.recipe ? recipeName(e.recipe) : buildingName(e.name);
  return (
    <g>
      <rect x={x - w / 2 + 0.06} y={y - h / 2 + 0.06} width={w - 0.12} height={h - 0.12} rx={0.15} fill={k.color} />
      {k.arrow && <path d="M0,-0.38 L0.28,0.22 L-0.28,0.22 Z" fill="#0b1220" transform={`translate(${x} ${y}) rotate(${turn})`} />}
      {k.text && <text x={x} y={y + 0.3} fontSize={Math.min(0.9, (w - 0.4) / (0.55 * label.length))} fill="#f8fafc" textAnchor="middle">{label}</text>}
    </g>
  );
}

/** Stationsname ohne Icon-Schreibweise: "[item=coal][…signal-output]" wird zu "Coal → Block". */
const stopLabel = (station = "") => station
  .replace("[virtual-signal=signal-input]", " → Netz").replace("[virtual-signal=signal-output]", " → Block")
  .replace(/\[[\w-]+=([^\]]+)\]/g, (_, id: string) => itemName(id));

const PAD = 3;
const LABEL_GAP = 16;
interface View { x: number; y: number; w: number; h: number }

export function BlueprintPreview({ text, machines, wide = 1, high = 1 }: { text: string; machines: PreviewMachine[]; wide?: number; high?: number }) {
  const [bp, setBp] = useState<Blueprint | null>(null);
  const [failed, setFailed] = useState(false);
  const [hover, setHover] = useState<Entity | null>(null);
  const [view, setView] = useState<View | null>(null);
  const [wires, setWires] = useState(false);
  // Als Text, damit eine gleiche Liste nicht alles neu zeichnet.
  const sizes = JSON.stringify(machines.map(m => [m.name, [m.width, m.height]]));
  const kindOf = useMemo<KindOf>(() => {
    const own = new Map<string, Kind>((JSON.parse(sizes) as [string, [number, number]][])
      .map(([name, [w, h]]) => [name, { ...kind("Maschine", "#475569", w, h), text: true }]));
    return e => own.get(e.name) ?? KINDS[e.name] ?? OTHER;
  }, [sizes]);
  const svg = useRef<SVGSVGElement>(null);
  const drag = useRef<{ x: number; y: number; view: View } | null>(null);

  useEffect(() => {
    let live = true;
    setFailed(false);
    decode(text).then(b => { if(live) { setBp(b); setHover(null); } }).catch(() => { if(live) setFailed(true); });
    return () => { live = false; };
  }, [text]);

  const full = useMemo<View | null>(() => {
    if(!bp || bp.entities.length === 0) return null;
    const xs = bp.entities.map(e => e.position.x), ys = bp.entities.map(e => e.position.y);
    // Die Namen stehen links neben den Gleisen und sollen ganz zu sehen sein (gut ein Tile je Zeichen).
    const labels = bp.entities.filter(e => e.station).map(e => e.position.x - LABEL_GAP - stopLabel(e.station).length * 1.1);
    const x = Math.min(...xs, ...labels) - PAD, y = Math.min(...ys) - PAD;
    return { x, y, w: Math.max(...xs) + PAD - x, h: Math.max(...ys) + PAD - y };
  }, [bp]);

  // Die Formen aendern sich beim Verschieben und Zeigen nicht; nur der Ausschnitt wandert.
  const shapes = useMemo(() => {
    if(!bp) return null;
    const layer = (e: Entity) => RAILS[e.name] ? 0 : e.orientation != null ? 2 : 1;
    return [...bp.entities].sort((a, b) => layer(a) - layer(b)).map(e => <Shape key={e.entity_number} e={e} k={kindOf(e)} />);
  }, [bp, kindOf]);
  const lines = useMemo(() => {
    if(!bp) return null;
    const at = new Map(bp.entities.map(e => [e.entity_number, e.position]));
    return (bp.wires ?? []).map(([a, port, b], i) => {
      const p = at.get(a), q = at.get(b);
      // Anschluss 5 ist Strom; ungerade ist rot, gerade gruen.
      const color = port === 5 ? "#f59e0b" : port % 2 === 1 ? "#f87171" : "#4ade80";
      return p && q && <line key={i} x1={p.x} y1={p.y} x2={q.x} y2={q.y} stroke={color} strokeWidth={0.18} />;
    });
  }, [bp]);

  const current = view ?? full;
  const toWorld = (cx: number, cy: number, v: View) => {
    const box = svg.current!.getBoundingClientRect();
    // preserveAspectRatio zentriert den Ausschnitt im Rahmen.
    const scale = Math.min(box.width / v.w, box.height / v.h);
    return {
      x: v.x + v.w / 2 + (cx - box.left - box.width / 2) / scale,
      y: v.y + v.h / 2 + (cy - box.top - box.height / 2) / scale,
      scale
    };
  };
  const zoom = (factor: number, at?: { x: number; y: number }) => {
    if(!current || !full) return;
    const w = Math.min(full.w, Math.max(12, current.w * factor)), f = w / current.w;
    const c = at ?? { x: current.x + current.w / 2, y: current.y + current.h / 2 };
    setView({ x: c.x - (c.x - current.x) * f, y: c.y - (c.y - current.y) * f, w, h: current.h * f });
  };
  // React haengt onWheel passiv an; dort liesse sich das Scrollen der Seite nicht verhindern.
  const zoomRef = useRef(zoom);
  zoomRef.current = zoom;
  const currentRef = useRef(current);
  currentRef.current = current;
  useEffect(() => {
    const el = svg.current;
    if(!el) return;
    const wheel = (ev: WheelEvent) => {
      ev.preventDefault();
      if(currentRef.current) zoomRef.current(ev.deltaY > 0 ? 1.2 : 1 / 1.2, toWorld(ev.clientX, ev.clientY, currentRef.current));
    };
    el.addEventListener("wheel", wheel, { passive: false });
    return () => el.removeEventListener("wheel", wheel);
  }, [bp]);

  if(failed) return <div className="text-warn text-sm">Die Ansicht konnte nicht gezeichnet werden.</div>;
  if(!bp || !current || !full) return <div className="h-96 text-sm text-gray-400">Wird gezeichnet …</div>;

  const move = (ev: React.PointerEvent) => {
    const d = drag.current;
    if(d) {
      const { scale } = toWorld(ev.clientX, ev.clientY, d.view);
      setView({ ...d.view, x: d.view.x - (ev.clientX - d.x) / scale, y: d.view.y - (ev.clientY - d.y) / scale });
      return;
    }
    const p = toWorld(ev.clientX, ev.clientY, current);
    const hits = bp.entities.filter(e => {
      const [w, h] = RAILS[e.name] ? [2, 2] : size(e, kindOf(e));
      return Math.abs(e.position.x - p.x) <= w / 2 && Math.abs(e.position.y - p.y) <= h / 2;
    });
    setHover(hits.find(e => !RAILS[e.name]) ?? hits[0] ?? null);
  };
  const stops = bp.entities.filter(e => e.name === "train-stop");
  const schedule = hover && bp.schedules?.find(s => s.locomotives.includes(hover.entity_number))?.schedule;
  const legend = [...new Map(bp.entities.filter(e => !RAILS[e.name]).map(e => [kindOf(e).label, kindOf(e)])).values()];
  const small = "px-1.5 py-0.5 rounded text-xs border border-panelborder text-gray-300 hover:bg-gray-700";
  const font = Math.min(2.2, current.w / 32);
  return (
    <div>
      <div className="flex items-center gap-1.5 mb-1">
        <button className={small} onClick={() => zoom(1 / 1.5)} aria-label="Vergrößern">+</button>
        <button className={small} onClick={() => zoom(1.5)} aria-label="Verkleinern">−</button>
        <button className={small} onClick={() => setView(null)}>Alles</button>
        <label className="text-xs text-gray-400 flex items-center gap-1.5 ml-2">
          <input type="checkbox" checked={wires} onChange={e => setWires(e.target.checked)} />
          Kabel zeigen
        </label>
        <span className="text-xs text-gray-500 ml-auto">{bp.entities.length} Teile</span>
      </div>
      <svg ref={svg} viewBox={`${current.x} ${current.y} ${current.w} ${current.h}`} role="img"
        aria-label={`Draufsicht ${bp.label ?? ""}`}
        className={`w-full h-96 bg-gray-950 border border-panelborder rounded touch-none ${drag.current ? "cursor-grabbing" : "cursor-grab"}`}
        onPointerDown={ev => {
          drag.current = { x: ev.clientX, y: ev.clientY, view: current };
          ev.currentTarget.setPointerCapture(ev.pointerId);
        }}
        onPointerUp={() => { drag.current = null; }} onPointerMove={move} onPointerLeave={() => setHover(null)}>
        {/* Die Zellen, in denen der Block einrastet, mit ihrem Gleisring und dem der Nachbarn. */}
        <rect x={0} y={0} width={wide * 128} height={high * 128} fill="none" stroke="#374151" strokeWidth={0.3} strokeDasharray="2 1.5" />
        <rect x={5} y={5} width={wide * 128 - 10} height={high * 128 - 10} fill="none" stroke="#1f2937" strokeWidth={0.7} />
        <rect x={-5} y={-5} width={wide * 128 + 10} height={high * 128 + 10} fill="none" stroke="#1f2937" strokeWidth={0.7} />
        {shapes}
        {wires && lines}
        {stops.map(s => (
          // Links neben den Gleisen ist der Block immer leer.
          <text key={s.entity_number} x={s.position.x - LABEL_GAP} y={s.position.y + font / 3} fontSize={font} fill="#fca5a5" textAnchor="end">
            {stopLabel(s.station)}
          </text>
        ))}
        {hover && (() => {
          const [w, h] = RAILS[hover.name] ? [2, 2] : size(hover, kindOf(hover));
          return <rect x={hover.position.x - w / 2} y={hover.position.y - h / 2} width={w} height={h}
            fill="none" stroke="#fff" strokeWidth={0.25} pointerEvents="none" />;
        })()}
      </svg>
      <div className="text-xs text-gray-300 h-8 mt-1 overflow-hidden">
        {hover ? (
          <>
            <ItemIcon name={hover.name} size={14} />{buildingName(hover.name)}{hover.recipe && ` mit ${recipeName(hover.recipe)}`} bei {hover.position.x} | {hover.position.y}
            {hover.direction != null && `, Richtung ${hover.direction}`}
            {hover.recipe && `, Rezept ${hover.recipe}`}
            {hover.station && <>, <RichText text={hover.station} size={14} /></>}
            {schedule && <>, fährt {schedule.records.map((r, i) => (
              <span key={i}>{i > 0 && " → "}<RichText text={r.station} size={14} /></span>
            ))}</>}
            {hover.items?.map(i => `, ${i.items.in_inventory?.reduce((n, slot) => n + (slot.count ?? 1), 0) ?? 1} × ${itemName(i.id.name)}`)}
          </>
        ) : <span className="text-gray-500">Zeige auf ein Teil für Details. Mausrad zoomt, Ziehen verschiebt.</span>}
      </div>
      <div className="flex flex-wrap gap-x-3 gap-y-0.5 text-xs text-gray-400">
        {legend.map(k => (
          <span key={k.label} className="whitespace-nowrap">
            <span className="inline-block w-2.5 h-2.5 rounded-sm mr-1 align-middle" style={{ background: k.color }} />{k.label}
          </span>
        ))}
      </div>
    </div>
  );
}

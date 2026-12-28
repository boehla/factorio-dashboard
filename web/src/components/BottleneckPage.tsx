import { useState } from "react";
import { ItemIcon } from "./ItemIcon";
import { RichText } from "./RichText";
import { duration } from "../lib/format";
import { copyText } from "../lib/planner";
import type { BlockedItem, Bottleneck, BottleneckReport, MapPos, UndeliveredItem } from "../lib/types";
import { itemName, translated } from "../lib/names";

// Die Startseite: nur Ursachen, auf die wirklich etwas wartet. Volle Tanks,
// stehende Bohrer und satte Maschinen kommen hier absichtlich nicht vor; die
// stehen unter "Details". Gerechnet wird im Server (BottleneckAnalyzer).

const KIND_LABEL: Record<string, string> = {
  too_few: "zu wenig Produktion",
  mined: "zu wenig Förderung",
  not_produced: "wird nicht hergestellt",
  blocked: "läuft über",
  burnt_output: "Asche staut",
  inserter: "Greifarm zu langsam",
  transport: "kommt nicht an",
  power: "kein Strom",
  fuel: "kein Brennstoff",
  depleted: "Feld leer",
  disabled: "abgeschaltet",
  cycle: "Kreislauf leer",
  not_started: "noch nicht in Betrieb"
};

const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

export function BottleneckPage({ report, problems, surface }:
  { report?: BottleneckReport; problems: any; surface: string }) {
  if(!report) return <p className="text-gray-400 py-12 text-center">Warte auf Daten aus dem Spiel …</p>;
  const roots = report.roots.filter(r => !r.minor);
  const idle = report.roots.filter(r => r.kind === "not_started");
  const incidents = ((problems?.problems ?? []) as any[])
    .filter(p => p.domain !== "bottleneck" && p.severity >= 0.3 && (!p.surface || p.surface === surface));

  return (
    <main className="w-full max-w-6xl mx-auto grid grid-cols-1 lg:grid-cols-3 gap-x-8 gap-y-6 pt-2">
      <section className="lg:col-span-2 min-w-0">
        <h2 className="text-xl font-semibold">
          {roots.length === 0 ? "Keine Engpässe" : roots.length === 1 ? "Hier hakt es" : `Hier hakt es, an ${roots.length} Stellen`}
        </h2>
        <p className="text-sm text-gray-400 mb-3">
          {roots.length === 0
            ? "Kein Zug und keine Kiste wartet auf fehlende Ware."
            : "Nur die Ursachen. Was daran hängt, löst sich danach von selbst."}
          {report.paused && <span className="text-warn"> Das Spiel ist pausiert, das ist der letzte Stand.</span>}
        </p>
        {!report.detailed && (
          <p className="text-sm text-warn mb-3">
            Der Mod im Spiel ist älter als 0.8.0. Requester-Kisten und Standorte fehlen, die Ursachen sind nur grob geschätzt.
          </p>
        )}
        {report.detailed && !report.paused && report.window_minutes < 7 && (
          <p className="text-sm text-gray-400 mb-3">
            Die Auslastung wird gerade erst gemessen. In den nächsten Minuten können Ursachen noch eine Stufe tiefer rutschen.
          </p>
        )}
        <ul className="flex flex-col gap-2">
          {roots.map(r => <RootCard key={`${r.item}|${r.kind}`} root={r} surface={surface} />)}
        </ul>
        {idle.length > 0 && (
          <p className="text-sm text-gray-400 mt-3">
            Noch nicht in Betrieb: {idle.map(r => <ItemName key={r.item} item={r.item} />)}
          </p>
        )}
      </section>

      <aside className="min-w-0 flex flex-col gap-6">
        <section>
          <h2 className="text-base font-semibold mb-2">Requester-Kisten ohne Ware</h2>
          {report.undelivered.length === 0
            ? <p className="text-sm text-gray-400">{report.detailed ? "Alle Anforderungen sind gedeckt." : "Dafür braucht es Mod 0.8.0."}</p>
            : <ul className="flex flex-col gap-2">
                {report.undelivered.map(u => <Undelivered key={u.item} entry={u} roots={report.roots} surface={surface} />)}
              </ul>}
        </section>

        {(incidents.length > 0 || report.mixed_trains.length > 0) && (
          <section>
            <h2 className="text-base font-semibold mb-2">Störungen</h2>
            <ul className="flex flex-col gap-2 text-sm">
              {report.mixed_trains.map(t => (
                <li key={t.id}>
                  <div>Zug falsch beladen: <RichText text={t.station} /></div>
                  <div className="text-gray-400">
                    {t.cargo.map(c => `${c.count} ${itemName(c.name)}`).join(" und ")}, steht seit {duration(t.wait_seconds)}
                    {" "}<CopyPosition pos={t.position} surface={surface} />
                  </div>
                </li>
              ))}
              {incidents.map((p, i) => (
                <li key={`${p.title}-${i}`}>
                  <div><RichText text={translated(p.title)} /></div>
                  <div className="text-gray-400"><RichText text={p.detail && translated(p.detail)} /></div>
                </li>
              ))}
            </ul>
          </section>
        )}
      </aside>
    </main>
  );
}

function RootCard({ root, surface }: { root: Bottleneck; surface: string }) {
  const [open, setOpen] = useState(false);
  const waiting = [
    root.research && "Forschung",
    root.trains > 0 && plural(root.trains, "Zug", "Züge"),
    root.chests > 0 && plural(root.chests, "Kiste", "Kisten")
  ].filter(Boolean) as string[];
  // Die Ursache selbst steht schon gross darueber.
  const others = root.blocked.filter(b => b.item !== root.item);

  return (
    <li className="bg-panel border border-panelborder rounded-lg p-4">
      <div className="flex items-start gap-3">
        <span className="shrink-0"><ItemIcon name={root.item} size={40} /></span>
        <div className="min-w-0 flex-1">
          <div className="flex flex-wrap items-baseline gap-x-3">
            <h3 className="text-lg font-semibold break-words" title={root.item}>{itemName(root.item)}</h3>
            <span className="text-sm text-warn">{KIND_LABEL[root.kind] ?? root.kind}</span>
          </div>
          <p className="text-sm text-gray-300 first-letter:uppercase">{translated(root.reason)}.</p>
          <p className="text-sm mt-1">
            <span className="text-ok">{translated(root.action)}</span>
            {root.position && <>{" "}<CopyPosition pos={root.position} surface={surface} /></>}
          </p>
        </div>
        <div className="text-right text-sm shrink-0 max-w-[9rem]">
          <div className="text-gray-400">es warten</div>
          <div className="font-medium">{waiting.map(w => <div key={w}>{w}</div>)}</div>
        </div>
      </div>

      {others.length > 0 && (
        <div className="mt-3 pt-3 border-t border-panelborder text-sm">
          <button className="flex w-full items-start gap-2 text-left" aria-expanded={open} onClick={() => setOpen(!open)}>
            <span className="text-gray-400 shrink-0">Blockiert</span>
            <span className="flex flex-wrap gap-x-3 gap-y-1 flex-1">
              {others.map(b => <ItemName key={b.item} item={b.item} />)}
            </span>
            <span className="text-sky-300 shrink-0">{open ? "Weg ausblenden" : "Weg zeigen"}</span>
          </button>
          {open && <ul className="mt-3 flex flex-col gap-3">{others.map(b => <Chain key={b.item} blocked={b} />)}</ul>}
        </div>
      )}
    </li>
  );
}

/** Von der wartenden Ware bis zur Ursache. */
function Chain({ blocked }: { blocked: BlockedItem }) {
  const who = [
    blocked.research && "Forschung wartet",
    blocked.trains > 0 && plural(blocked.trains, "Zug wartet", "Züge warten"),
    blocked.chests > 0 && plural(blocked.chests, "Kiste wartet", "Kisten warten")
  ].filter(Boolean).join(", ");
  return (
    <li>
      <div className="text-gray-400">
        {who}{blocked.wait_seconds > 0 && ` seit ${duration(blocked.wait_seconds)}`}
      </div>
      <div className="flex flex-wrap items-center gap-x-1.5 gap-y-1">
        {blocked.chain.map((s, i) => (
          <span key={i} className="whitespace-nowrap" title={s.note && translated(s.note)}>
            {i > 0 && <span className="text-gray-500 mr-1.5" aria-hidden>←</span>}
            <span className={i === blocked.chain.length - 1 ? "text-warn" : ""}><ItemName item={s.item} /></span>
          </span>
        ))}
      </div>
    </li>
  );
}

function Undelivered({ entry, roots, surface }: { entry: UndeliveredItem; roots: Bottleneck[]; surface: string }) {
  const own = roots.find(r => r.item === entry.root && r.kind === entry.root_kind);
  return (
    <li className="text-sm">
      <div className="flex items-baseline justify-between gap-2">
        <ItemName item={entry.item} />
        <span className="text-gray-300 shrink-0">{plural(entry.chests, "Kiste", "Kisten")}</span>
      </div>
      <div className="text-gray-400">
        {entry.root && entry.root !== entry.item
          ? <>wegen <ItemName item={entry.root} /></>
          : own ? translated(own.reason) : KIND_LABEL[entry.root_kind]}
        {entry.positions[0] && <>{" "}<CopyPosition pos={entry.positions[0]} surface={surface} /></>}
      </div>
    </li>
  );
}

function ItemName({ item }: { item: string }) {
  return <span className="whitespace-nowrap" title={item}><ItemIcon name={item} size={18} />{itemName(item)}</span>;
}

/** Kopiert den Ort als Kartenlink: im Spiel in den Chat einfügen und anklicken. */
function CopyPosition({ pos, surface }: { pos: MapPos; surface: string }) {
  const [copied, setCopied] = useState(false);
  const copy = async () => {
    await copyText(`[gps=${pos.x},${pos.y},${surface}]`);
    setCopied(true);
    setTimeout(() => setCopied(false), 1500);
  };
  return (
    <button onClick={copy} className="text-sky-300 hover:underline whitespace-nowrap"
      title="Kartenlink kopieren, im Spiel in den Chat einfügen und anklicken">
      {copied ? "kopiert" : `bei ${pos.x}, ${pos.y}`}
    </button>
  );
}

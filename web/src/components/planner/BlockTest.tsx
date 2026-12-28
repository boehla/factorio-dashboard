import { useCallback, useEffect, useState } from "react";
import type { BlockTestAnswer, BlockTestFlow, BlockTestReport, BlockTestStatus, BlueprintRequest, BlueprintStage } from "../../lib/types";
import { count, num, perSec, plannerApi, rate } from "../../lib/planner";
import { ItemIcon } from "../ItemIcon";
import { buildingName, itemName } from "../../lib/names";

const UNAVAILABLE: Record<string, string> = {
  disabled: "Der Testlauf ist in den Einstellungen des Dashboards ausgeschaltet.",
  no_factorio: "Das Dashboard findet factorio.exe nicht. Trage den Pfad unter BlockTest:FactorioPath ein.",
  no_mods: "Das Dashboard findet den Mods-Ordner nicht. Trage ihn unter BlockTest:ModsPath ein."
};

const FAILED: Record<string, string> = {
  timeout: "Der Test war im Zeitlimit nicht fertig. Mit einem kleineren Block klappt es eher.",
  crashed: "Factorio hat den Test abgebrochen.",
  error: "Der Test ließ sich nicht starten."
};

const VERDICT: Record<BlockTestReport["verdict"], { text: string; tone: string }> = {
  ok: { text: "Läuft wie geplant", tone: "text-ok" },
  filling: { text: "Läuft, legt aber noch Vorrat an", tone: "text-ok" },
  slow: { text: "Läuft, aber langsamer als geplant", tone: "text-warn" },
  idle: { text: "Die Maschinen stehen", tone: "text-crit" },
  problems: { text: "Es gibt Probleme", tone: "text-crit" }
};

const STATUS: Record<string, string> = {
  item_ingredient_shortage: "Zutaten fehlen",
  fluid_ingredient_shortage: "Fluid fehlt",
  no_ingredients: "Zutaten fehlen",
  full_output: "Produkt fließt nicht ab",
  waiting_for_space_in_destination: "Produkt fließt nicht ab",
  full_burnt_result_output: "Asche wird nicht abgeholt",
  no_power: "kein Strom",
  low_power: "zu wenig Strom",
  not_plugged_in_electric_network: "nicht am Stromnetz",
  no_fuel: "kein Brennstoff",
  no_recipe: "kein Rezept",
  no_input_fluid: "Fluid zum Heizen fehlt",
  low_input_fluid: "zu wenig Fluid zum Heizen"
};

function problemText({ name: id, ...p }: BlockTestReport["problems"][number]): string {
  const name = buildingName(id);
  const many = p.count > 1 ? `${p.count} × ` : "";
  switch(p.code) {
    case "import": return "Das Spiel kann den Blueprint nicht lesen.";
    case "unbuilt": return `${many}${name} ließ sich nicht bauen.`;
    case "collision": return `Der Block würde ${many}${name} vom Gleisring abreißen.`;
    case "module": return `${many}${name} nimmt ${itemName(p.detail)} nicht an.`;
    case "station": return `Die Station ${id} gehört zu keiner Ware.`;
    case "wagon": return `An der Station ${id} ist kein Platz für einen Waggon.`;
    case "power": return `${many}${name} hat keinen Stromanschluss.`;
    case "foreign": return `An der Station für ${itemName(p.detail)} kommt ${itemName(id)} an.`;
    case "not_delivered": return `${itemName(id)} kommt nicht an der Lieferstation an.`;
    default: return `Fehler im Testfeld: ${p.detail}`;
  }
}

const place = (x: number | null, y: number | null) => x == null || y == null ? "" : `bei ${num(x)} / ${num(y)}`;

/** Fragt den Stand ab, solange ein Test läuft. */
export function useBlockTest(): { answer: BlockTestAnswer | null; running: boolean; start: (req: BlueprintRequest, stage?: BlueprintStage) => Promise<void>; cancel: () => Promise<void> } {
  const [answer, setAnswer] = useState<BlockTestAnswer | null>(null);
  const state = answer?.status?.state;
  const running = state === "loading" || state === "running";
  // Ein älterer Server kennt den Test nicht; dann bleibt der Knopf weg.
  const refresh = useCallback(() => plannerApi.blockTest().then(setAnswer).catch(() => { }), []);
  useEffect(() => { refresh(); }, [refresh]);
  useEffect(() => {
    if(!running) return;
    const timer = setInterval(refresh, 1000);
    return () => clearInterval(timer);
  }, [running, refresh]);
  const start = async (req: BlueprintRequest, stage?: BlueprintStage) => setAnswer(await plannerApi.startBlockTest(req, stage));
  const cancel = async () => setAnswer(await plannerApi.cancelBlockTest());
  return { answer, running, start, cancel };
}

export const testUnavailable = (answer: BlockTestAnswer | null) => answer?.unavailable ? UNAVAILABLE[answer.unavailable] : null;

function FlowList({ title, flows }: { title: string; flows: BlockTestFlow[] }) {
  if(flows.length === 0) return null;
  return (
    <div className="min-w-0">
      <div className="text-xs text-gray-400">{title}</div>
      {flows.map(f => (
        <div key={f.item} className="flex items-center gap-1.5 text-xs py-0.5">
          <ItemIcon name={f.item} size={18} />
          <span className="truncate flex-1" title={f.item}>{itemName(f.item)}</span>
          <span className={`whitespace-nowrap ${f.short ? "text-warn" : ""}`}>{perSec(f.actual)}</span>
          <span className="whitespace-nowrap text-gray-400">{f.planned != null && `von ${rate(f.planned)}`}</span>
        </div>
      ))}
    </div>
  );
}

function Report({ report, cutShort }: { report: BlockTestReport; cutShort: boolean }) {
  const verdict = VERDICT[report.verdict];
  return (
    <>
      <div className="flex flex-wrap items-baseline gap-x-3">
        <span className={`font-bold ${verdict.tone}`}>{verdict.text}</span>
        {report.machines > 0 && <span>{report.working} von {count(report.machines, "Maschine arbeitet", "Maschinen arbeiten")}</span>}
        {report.machines > 0 && <span className="text-gray-400">Leistung {Math.round(report.load * 100)} % vom Plan</span>}
        {report.siteMachines > 0 && <span className="text-gray-400">Nebenanlagen: {report.siteWorking} von {report.siteMachines} arbeiten</span>}
      </div>
      {report.problems.map((p, i) => (
        <div key={i} className="text-xs text-warn">{problemText(p)} <span className="text-gray-400">{place(p.x, p.y)}</span></div>
      ))}
      {report.causes.slice(0, 4).map((c, i) => (
        <div key={i} className="text-xs">
          {count(c.count, "Maschine schafft", "Maschinen schaffen")} nur {Math.round(c.load * 100)} %
          {c.status && <>: {STATUS[c.status] ?? c.status}{c.missing.length > 0 && ` (${c.missing.map(itemName).join(", ")})`}, {Math.round(c.share * 100)} % der Zeit</>}
          {" "}<span className="text-gray-400">{c.count > 1 && "z. B. "}{place(c.x, c.y)}</span>
        </div>
      ))}
      {report.verdict === "filling" && (
        <div className="text-xs">
          Der Block füllt noch seinen Vorrat an {report.filling.map(itemName).join(", ")} und verbraucht dafür einen Teil des Produkts. Ist er voll, kommt
          die geplante Menge heraus.
        </div>
      )}
      <div className="grid sm:grid-cols-2 gap-x-6 gap-y-2 mt-1">
        <FlowList title="Input" flows={report.inputs} />
        <FlowList title="Output" flows={report.outputs} />
      </div>
      <p className="text-xs text-gray-400 mt-1">
        {num(report.minutes)} Spielminuten gemessen{cutShort && ", dann kam das Zeitlimit"}. Waggons werden dabei ständig gefüllt und geleert, echte Züge
        fahren nicht.
      </p>
    </>
  );
}

function progressText(s: BlockTestStatus): string {
  const r = s.report;
  if(!r) return "Factorio lädt die Mods";
  const now = r.machines > 0 ? `, ${r.workingNow} von ${count(r.machines, "Maschine arbeitet", "Maschinen arbeiten")} gerade` : "";
  return r.phase === "warmup" ? `Der Block läuft an, Spielminute ${Math.ceil(r.totalMinutes)}${now}`
    : `Messung, Spielminute ${Math.ceil(r.minutes)} von ${Math.ceil(s.measureMinutes)}${now}`;
}

/** Fortschritt oder Ergebnis. Ein Ergebnis gehört zu genau einem Block und verschwindet, sobald sich der ändert. */
export function BlockTestPanel({ answer, blueprintId, onCancel }:
  { answer: BlockTestAnswer | null; blueprintId: string | null; onCancel: () => void }) {
  const [stopping, setStopping] = useState(false);
  const s = answer?.status;
  const running = s?.state === "loading" || s?.state === "running";
  useEffect(() => { if(!running) setStopping(false); }, [running]);
  if(!s || (!running && s.blueprintId !== blueprintId) || s.state === "cancelled") return null;
  return (
    <div className="mt-2 p-2 rounded border border-panelborder">
      {running && (
        <div className="flex flex-wrap items-center gap-2">
          <span role="status" className="flex-1 min-w-0 text-xs">
            {s.blueprintId !== blueprintId && <>Test für {s.label}: </>}{progressText(s)} … <span className="text-gray-400">{s.seconds} s</span>
          </span>
          <button className="px-2 py-0.5 rounded text-xs border border-panelborder hover:bg-gray-700 disabled:opacity-40" disabled={stopping}
            onClick={() => { setStopping(true); onCancel(); }}>Abbrechen</button>
        </div>
      )}
      {s.state === "failed" && (
        <div className="text-warn">
          {FAILED[s.error ?? ""] ?? FAILED.error}
          {s.output && <pre className="text-xs text-gray-400 whitespace-pre-wrap break-words max-h-24 overflow-auto">{s.output}</pre>}
        </div>
      )}
      {s.state === "done" && s.report && <Report report={s.report} cutShort={s.cutShort} />}
      {!s.cleanedUp && !running && (
        <p className="text-xs text-warn">Der Testordner ließ sich noch nicht löschen. Das Dashboard versucht es beim nächsten Test noch einmal.</p>
      )}
    </div>
  );
}

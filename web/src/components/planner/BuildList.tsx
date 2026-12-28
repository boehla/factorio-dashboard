import type { BuildEntry, BuildListData, BuildVariant, MachineEstimate, RequestedItem, SupplyDemand } from "../../lib/types";
import { count, num, perSec, rate, type RecipeInfo } from "../../lib/planner";
import { ItemIcon } from "../ItemIcon";
import { RecipeName } from "./RecipePicker";
import { ResearchButton } from "./ResearchButton";
import { Section } from "./Section";
import { BlueprintButton } from "./BlueprintDialog";
import { bothNames, buildingName, itemMatches, itemName, techName } from "../../lib/names";

export interface BuildListActions {
  onOnSite: (item: string) => void;
  onLater: (item: string, on: boolean) => void;
  onPlan: (item: string) => void;
  onOpenChain: (id: number, item: string) => void;
}
interface Common extends BuildListActions {
  surface: string;
  recipe: (name: string) => RecipeInfo | undefined;
  chainTarget: (id: number) => string;
  /** Mehr als eine Chain in der Liste: dann steht dabei, wofuer das Item ist. */
  showChains: boolean;
}

const small = "px-1.5 py-0.5 rounded text-xs border border-panelborder text-gray-400 hover:text-gray-100 hover:bg-gray-700 whitespace-nowrap";

function Names({ items, max = 4 }: { items: string[]; max?: number }) {
  return (
    <span title={items.map(n => bothNames(n)).join("\n")}>
      {items.slice(0, max).map((n, i) => (
        <span key={n} className="whitespace-nowrap">
          {i > 0 && ", "}<ItemIcon name={n} size={14} />{itemName(n)}
        </span>
      ))}
      {items.length > max && ` und ${items.length - max} weitere`}
    </span>
  );
}

function Machines({ est }: { est: MachineEstimate }) {
  const text = est.measured
    ? "mit dem gemessenen Tempo der laufenden Maschinen"
    : `mit dem Grundtempo von ${est.building && buildingName(est.building)}, dem kleinsten passenden Gebäude, ohne Module`;
  return (
    <span className="whitespace-nowrap" title={`${num(est.count)} Maschinen, gerechnet ${text}`}>
      ca. {Math.ceil(est.count - 1e-6).toLocaleString("de-DE")} ×{" "}
      {est.building ? <ItemIcon name={est.building} size={16} fallback={buildingName(est.building)} /> : "Maschinen"}
      {est.needsModules && <span className="text-gray-500">(mit Modulen viel weniger)</span>}
    </span>
  );
}

function VariantLine({ v, several, c }: { v: BuildVariant; several: boolean; c: Common }) {
  const last = v.techs[v.techs.length - 1];
  return (
    <div className="text-xs text-gray-400 flex flex-wrap items-center gap-x-3 gap-y-0.5">
      <span className="whitespace-nowrap">
        <RecipeName name={v.recipe} info={c.recipe(v.recipe)} className="text-gray-300" />
        {several && v.places > 1 && ` (${v.places} Stellen)`}
      </span>
      <span className="flex items-center" aria-hidden>
        {v.ingredients.map(i => (
          <span key={i.name} title={`${num(i.amount)} × ${itemName(i.name)}`}
            className={`rounded ${v.missing.includes(i.name) ? "bg-warn/30"
              : v.localOnly.includes(i.name) ? "bg-sky-500/30" : ""} pl-0.5`}>
            <ItemIcon name={i.name} size={18} />
          </span>
        ))}
      </span>
      {v.missing.length > 0 && <span>wartet auf <Names items={v.missing} /></span>}
      {last && (
        <span className="text-sky-300" title={v.techs.map(techName).join("\n")}>
          Forschung: {techName(last)}{v.techs.length > 1 && ` (${v.techs.length} fehlen)`}
        </span>
      )}
      {v.tier === "researchable" && <ResearchButton techs={v.techs} />}
      {v.tier === "locked" && <span className="text-crit">Rezept ist gesperrt</span>}
      {v.tier === "out_of_reach" && <span>braucht ein späteres Science Pack</span>}
      {v.localOnly.length > 0 && <span className="text-sky-400">nur lokal: <Names items={v.localOnly} /></span>}
      {v.cycle.length > 0 && <span>braucht Startmenge: <Names items={v.cycle} /></span>}
      {v.requiredPerMin != null && v.requiredPerMin > 0 && several && <span>{perSec(v.requiredPerMin)}</span>}
      {v.machines && v.machines.count > 0 && <Machines est={v.machines} />}
    </div>
  );
}

const REASON: Record<string, string> = {
  mine: "Erzfeld erschließen",
  unplanned: "noch kein Rezept gewählt",
  unreachable: "alle Rezepte brauchen ein späteres Science Pack oder sind gesperrt",
  no_recipe: "kein Rezept bekannt"
};

function EntryRow({ e, c }: { e: BuildEntry; c: Common }) {
  return (
    <div className="px-3 py-1.5 flex items-start gap-2 hover:bg-white/5">
      <ItemIcon name={e.item} size={24} />
      <div className="flex-1 min-w-0">
        <div className="flex flex-wrap items-baseline gap-x-2 text-sm">
          <button className="font-medium hover:underline" title="Im Baum zeigen"
            onClick={() => c.onOpenChain(e.chains[0], e.item)}><span title={e.item}>{itemName(e.item)}</span></button>
          {e.requiredPerMin != null && e.requiredPerMin > 0 &&
            <span className="text-xs tabular-nums">{perSec(e.requiredPerMin)}</span>}
          {e.unlocks > 0 && <span className="text-xs text-gray-500">{count(e.unlocks, "Item wartet", "Items warten")} darauf</span>}
          {e.requestStations > 0 && <span className="text-xs text-warn">
            {e.requestStations === 1 ? "Station fordert es schon an" : `${e.requestStations} Stationen fordern es schon an`}
          </span>}
          {e.variants.length > 1 && <span className="text-xs text-gray-400">mit {e.variants.length} Rezepten eingeplant</span>}
          {c.showChains && (
            <span className="text-xs text-gray-500">
              für {e.chains.map(id => (
                <ItemIcon key={id} name={c.chainTarget(id)} size={14} fallback={itemName(c.chainTarget(id))} />
              ))}
            </span>
          )}
        </div>
        {e.variants.map(v => <VariantLine key={v.recipe} v={v} several={e.variants.length > 1} c={c} />)}
        {e.variants.length === 0 && (
          <div className="text-xs text-gray-400">
            {e.reason === "burnt"
              ? <>entsteht beim Verbrennen von <Names items={[e.note ?? ""]} /></>
              : REASON[e.reason ?? "no_recipe"]}
          </div>
        )}
      </div>
      {e.variants.length > 0 && (
        <BlueprintButton className={small} surface={c.surface} item={e.item} recipes={e.variants.map(v => v.recipe)} />
      )}
      <button className={small} title="Entsteht immer vor Ort und gilt ab jetzt überall als vorhanden"
        onClick={() => c.onOnSite(e.item)}>on-site</button>
      <button className={small} title={e.later ? "Zurück in die Bauliste" : "In die Liste „Später“ verschieben"}
        onClick={() => c.onLater(e.item, !e.later)}>{e.later ? "zurück" : "später"}</button>
    </div>
  );
}

function RequestedRow({ r, c }: { r: RequestedItem; c: Common }) {
  return (
    <div className="px-3 py-1.5 flex items-center gap-2 hover:bg-white/5">
      <ItemIcon name={r.item} size={24} />
      <div className="flex-1 min-w-0 text-sm flex flex-wrap items-baseline gap-x-2">
        <span className="font-medium" title={r.item}>{itemName(r.item)}</span>
        <span className="text-xs text-gray-400">
          {count(r.stations, "Station", "Stationen")}
          {r.machines > 0 && ` · ${count(r.machines, "Maschine läuft", "Maschinen laufen")}, aber ohne Lieferstation`}
        </span>
      </div>
      {r.planned
        ? <span className="text-xs text-gray-500">schon eingeplant</span>
        : <button className={small} title="Neue Chain für dieses Item anlegen" onClick={() => c.onPlan(r.item)}>einplanen</button>}
      <button className={small} onClick={() => c.onLater(r.item, !r.later)}
        title={r.later ? "Zurück in die Bauliste" : "Station ist vorgesehen, geliefert wird erst später"}>
        {r.later ? "zurück" : "später"}
      </button>
    </div>
  );
}

function RunningRow({ s, c }: { s: SupplyDemand; c: Common }) {
  return (
    <div className="px-3 py-1 flex items-center gap-2 hover:bg-white/5">
      <ItemIcon name={s.item} size={20} />
      <div className="flex-1 min-w-0 text-sm flex flex-wrap items-baseline gap-x-2">
        <button className="font-medium hover:underline" title="Im Baum zeigen"
          onClick={() => c.onOpenChain(s.chains[0], s.item)}><span title={s.item}>{itemName(s.item)}</span></button>
        <span className="text-xs text-gray-400">
          {count(s.machines, "Maschine", "Maschinen")}
          {s.producedPerMin > 0 && ` · ${perSec(s.producedPerMin)}`}
          {s.requiredPerMin != null && ` · ${perSec(s.requiredPerMin)} zusätzlich nötig`}
        </span>
        {s.requestStations > 0 && <span className="text-xs text-warn">Station fordert es schon an</span>}
      </div>
      <button className={small} title="Entsteht immer vor Ort und gilt ab jetzt überall als vorhanden"
        onClick={() => c.onOnSite(s.item)}>on-site</button>
    </div>
  );
}

function DemandRow({ s }: { s: SupplyDemand }) {
  const spare = s.producedPerMin - s.consumedPerMin;
  const short = spare < (s.requiredPerMin ?? 0);
  return (
    <div className="px-3 py-1 flex items-center gap-2 text-sm">
      <ItemIcon name={s.item} size={20} />
      <span className="flex-1 min-w-0 truncate" title={s.item}>{itemName(s.item)}</span>
      <span className={`tabular-nums ${short ? "text-warn" : "text-ok"}`}
        title={short ? "Der aktuelle Überschuss reicht dafür nicht" : "Der aktuelle Überschuss reicht"}>
        +{perSec(s.requiredPerMin ?? 0)}
      </span>
      <span className="text-xs text-gray-500 tabular-nums w-56 text-right">
        jetzt {rate(s.producedPerMin)} erzeugt, {rate(s.consumedPerMin)} verbraucht
      </span>
    </div>
  );
}

export function BuildList({ data, query, ...c }: { data: BuildListData; query: string } & Common) {
  const hit = (name: string) => itemMatches(name, query);
  const entries = data.entries.filter(e => hit(e.item));
  const section = (s: BuildEntry["section"]) => entries.filter(e => e.section === s && !e.later);
  const ready = section("ready"), waiting = section("waiting"), research = section("research"), open = section("open");
  const requested = data.requested.filter(r => hit(r.item));
  const askedNow = requested.filter(r => !r.later);
  const running = data.supplies.filter(s => s.supply === "running" && hit(s.item));
  const demand = data.supplies.filter(s => s.supply !== "running" && (s.requiredPerMin ?? 0) > 0 && hit(s.item))
    .sort((a, b) => (b.requiredPerMin ?? 0) - (a.requiredPerMin ?? 0));
  // Ohne Maschinen- und Erzdaten saehe jede Lieferstation so aus.
  const idle = data.missingData.length > 0 ? [] : data.supplies.filter(s => s.noSource && hit(s.item));
  // Ein Item kann angefordert und zugleich eingeplant sein; unter "Spaeter" reicht einmal.
  const laterEntries = entries.filter(e => e.later);
  const laterNames = new Set(laterEntries.map(e => e.item));
  const laterAsked = requested.filter(r => r.later && !laterNames.has(r.item));

  const rows = (list: BuildEntry[]) => list.map(e => <EntryRow key={e.item} e={e} c={c} />);
  const nothing = entries.length + requested.length + running.length === 0;

  return (
    <div className="flex flex-col gap-2">
      {idle.length > 0 && (
        <div className="text-sm px-3 py-2 rounded-lg border border-warn/40 bg-warn/10">
          Lieferstation vorhanden, aber nichts stellt es her: <Names items={idle.map(s => s.item)} max={8} />
        </div>
      )}
      <Section id="requested" title="Angefordert, niemand liefert" count={askedNow.length} color="text-crit"
        hint="Stationen warten auf diese Items, unabhängig von den Chains">
        {askedNow.map(r => <RequestedRow key={r.item} r={r} c={c} />)}
      </Section>
      <Section id="ready" title="Jetzt baubar" count={ready.length} color="text-ok" hint="alle Zutaten sind da">
        {rows(ready)}
      </Section>
      <Section id="waiting" title="Wartet auf andere Items" count={waiting.length} color="text-warn"
        hint="niedrigste Stufe zuerst">
        {rows(waiting)}
      </Section>
      <Section id="open" title="Rezept offen" count={open.length} color="text-gray-200"
        hint="„Zerlegen“ an der Chain wählt Rezepte, soweit welche erreichbar sind">
        {rows(open)}
      </Section>
      <Section id="research" title="Braucht Forschung" count={research.length} color="text-sky-300">
        {rows(research)}
      </Section>
      <Section id="running" title="Läuft lokal, nicht am Zug" count={running.length} color="text-sky-400"
        hint="wird hergestellt, hat aber keine Lieferstation">
        {running.map(s => <RunningRow key={s.item} s={s} c={c} />)}
      </Section>
      <Section id="demand" title="Zusatzbedarf an vorhandenen Items" count={demand.length} color="text-gray-200"
        hint="aus den Zielraten der Chains" defaultOpen={false}>
        {demand.map(s => <DemandRow key={s.item} s={s} />)}
      </Section>
      <Section id="later" title="Später" count={laterEntries.length + laterAsked.length} color="text-gray-400"
        defaultOpen={false}>
        {laterAsked.map(r => <RequestedRow key={r.item} r={r} c={c} />)}
        {rows(laterEntries)}
      </Section>
      {nothing && (
        <div className="text-sm text-gray-500 p-4 bg-panel border border-panelborder rounded-lg text-center">
          {query ? "Kein Treffer in der Bauliste." : "Nichts offen."}
        </div>
      )}
    </div>
  );
}

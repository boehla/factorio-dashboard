import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { BuildListData, ItemFlag, SupplyChain } from "../lib/types";
import { plannerApi, useRecipeLookup, useStored } from "../lib/planner";
import { ItemIcon } from "./ItemIcon";
import { SearchInput } from "./SearchInput";
import { BuildList } from "./planner/BuildList";
import { ChainCard, type Focus } from "./planner/ChainCard";
import { ItemPicker } from "./planner/ItemPicker";
import { OnSitePanel } from "./planner/OnSitePanel";
import { itemName } from "../lib/names";

const REFRESH_MS = 30000;
const MISSING: Record<string, string> = { stations: "Zugstationen", assemblers: "Maschinen", resources: "Erzfelder" };

/**
 * Oben die gemeinsame Bauliste ueber alle (gefilterten) Chains: was ist offen
 * und womit kann man anfangen. Darunter je Chain der Baum mit den Rezepten.
 */
export function SupplyChainPlanner({ planet }: { planet: string }) {
  const [chains, setChains] = useState<SupplyChain[] | null>(null);
  const [data, setData] = useState<BuildListData | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [revision, setRevision] = useState(0);
  const [query, setQuery] = useState("");
  const [focus, setFocus] = useState<Focus | null>(null);
  const [showOnSite, setShowOnSite] = useStored("fdash-planner-onsite", false);
  const [hidePresent, setHidePresent] = useStored("fdash-planner-hide-present", false);
  const [expanded, setExpanded] = useStored<Record<number, boolean>>("fdash-expanded-chains", {});
  // Ausgewaehlte Chains je Planet; leer heisst alle.
  const [filters, setFilters] = useStored<Record<string, number[]>>("fdash-planner-filter", {});
  const { recipe, items } = useRecipeLookup();

  const refresh = useCallback(() => setRevision(r => r + 1), []);

  // Neueste zuerst, nach Id: die Liste vom Server ist nach letzter Aenderung
  // sortiert, damit wuerden die Knoepfe bei jeder Bearbeitung umspringen.
  const own = useMemo(() => (chains ?? []).filter(c => c.surface === planet).sort((a, b) => b.id - a.id), [chains, planet]);
  // Geloeschte Chains koennen noch im gemerkten Filter stehen.
  const active = useMemo(() => (filters[planet] ?? []).filter(id => own.some(c => c.id === id)), [filters, planet, own]);
  const activeKey = active.join(",");
  const visible = active.length === 0 ? own : own.filter(c => active.includes(c.id));

  useEffect(() => {
    plannerApi.chains().then(setChains).catch(() => setError("Chains konnten nicht geladen werden."));
  }, [planet]);

  useEffect(() => {
    if(chains === null) return;
    let stale = false;
    plannerApi.buildList(planet, activeKey === "" ? null : activeKey.split(",").map(Number))
      .then(d => { if(!stale) { setData(d); setError(null); } })
      .catch(() => { if(!stale) setError("Die Bauliste lässt sich gerade nicht berechnen. Läuft das Dashboard und sind Spieldaten da?"); });
    return () => { stale = true; };
  }, [planet, activeKey, revision, chains]);

  useEffect(() => {
    const timer = setInterval(() => { if(!document.hidden) refresh(); }, REFRESH_MS);
    return () => clearInterval(timer);
  }, [refresh]);

  const attempt = async (what: string, run: () => Promise<unknown>) => {
    try { await run(); } catch { setError(what); }
    refresh();
  };

  const complete = data !== null && data.missingData.length === 0;

  const toggleFilter = (id: number) => setFilters(f => ({
    ...f, [planet]: active.includes(id) ? active.filter(x => x !== id) : [...active, id]
  }));

  const createChain = (item: string) => attempt("Chain konnte nicht angelegt werden.", async () => {
    const c = await plannerApi.create(planet, item);
    if(complete) await plannerApi.breakdown(c.id);
    // Sonst waere die neue Chain bei gesetztem Filter unsichtbar.
    if(active.length > 0) setFilters(f => ({ ...f, [planet]: [...active, c.id] }));
    setChains(await plannerApi.chains());
  });

  const updateChain = async (id: number, change: { targetItem?: string; recipeName?: string; targetPerMin?: number }) => {
    try {
      await plannerApi.update(id, change);
      setChains(prev => prev && prev.map(c => c.id !== id ? c : {
        ...c, ...change,
        targetPerMin: change.targetPerMin === undefined ? c.targetPerMin : change.targetPerMin || null
      }));
    } catch { setError("Änderung konnte nicht gespeichert werden."); }
    refresh();
  };

  const deleteChain = (id: number) => attempt("Chain konnte nicht gelöscht werden.", async () => {
    await plannerApi.remove(id);
    setChains(prev => prev && prev.filter(c => c.id !== id));
  });

  const setFlag = (names: string[], flag: ItemFlag, on: boolean) => attempt("Markierung konnte nicht gespeichert werden.",
    async () => { for(const n of names) await plannerApi.setFlag(planet, n, flag, on); });
  const onOnSite = (item: string) => setFlag([item], "onsite", true);

  const nonce = useRef(0);
  const openChain = (id: number, item: string) => {
    setExpanded(e => ({ ...e, [id]: true }));
    setFocus({ chain: id, item, nonce: ++nonce.current });
  };

  const targets = useMemo(() => new Map(own.map(c => [c.id, c.targetItem])), [own]);
  // Zahl der offenen Items, oder ein Haken, wenn das Ziel schon laeuft.
  const openCount = (id: number) => {
    const s = data?.chains.find(c => c.id === id);
    return !s ? null : s.status === "open" ? s.ready + s.waiting + s.research + s.open : "✓";
  };
  const chip = (on: boolean) => `flex items-center px-2 py-0.5 rounded text-xs border ${on
    ? "bg-panelborder border-gray-500 text-gray-100" : "border-panelborder text-gray-400 hover:text-gray-100"}`;

  return (
    <div className="flex flex-col gap-3">
      <div className="flex flex-wrap items-center gap-2">
        <h2 className="text-lg font-bold mr-1">Bauliste</h2>
        {own.length > 0 && (
          <>
            <button className={chip(active.length === 0)} aria-pressed={active.length === 0}
              onClick={() => setFilters(f => ({ ...f, [planet]: [] }))}>Alle Chains</button>
            {own.map(c => {
              const n = openCount(c.id);
              return (
                <button key={c.id} className={chip(active.includes(c.id))} aria-pressed={active.includes(c.id)}
                  onClick={() => toggleFilter(c.id)}>
                  <ItemIcon name={c.targetItem} size={16} />{itemName(c.targetItem)}
                  {n !== null && <span className="ml-1.5 text-gray-500 tabular-nums">{n}</span>}
                </button>
              );
            })}
          </>
        )}
        <ItemPicker items={items} label="+ Neue Chain" onPick={createChain} />
        <div className="ml-auto flex items-center gap-2">
          <SearchInput value={query} onChange={setQuery} placeholder="Item in der Liste…" className="w-44" />
          <button className={chip(showOnSite)} aria-expanded={showOnSite} onClick={() => setShowOnSite(!showOnSite)}>
            On-site {data?.onSite.length ?? 0}
            {data && data.suggestions.length > 0 && <span className="ml-1.5 text-warn">{data.suggestions.length} Vorschläge</span>}
          </button>
        </div>
      </div>

      {error && (
        <div className="text-sm px-3 py-2 rounded-lg border border-crit/50 bg-crit/10 flex">
          <span className="flex-1">{error}</span>
          <button className="text-gray-400 hover:text-gray-100" aria-label="Meldung schließen" onClick={() => setError(null)}>×</button>
        </div>
      )}
      {data && !complete && (
        <div className="text-sm px-3 py-2 rounded-lg border border-warn/40 bg-warn/10">
          Für diesen Planeten fehlen noch Spieldaten: {data.missingData.map(j => MISSING[j] ?? j).join(", ")}.
          Die Liste ist deshalb unvollständig und Zerlegen gesperrt. Nach einem Mod-Update dauert das ein paar Minuten.
        </div>
      )}
      {data && !data.exactAvailability && (
        <div className="text-xs text-gray-400 px-3 py-1.5 rounded-lg border border-panelborder">
          Welche Rezepte freigeschaltet sind, ist hier nur aus den Technologien hergeleitet. Genau weiß es der Mod ab Version 0.4.0.
        </div>
      )}

      {showOnSite && data && (
        <OnSitePanel onSite={data.onSite} suggestions={data.suggestions} items={items} onFlag={setFlag} />
      )}

      {data && (
        <BuildList data={data} surface={planet} query={query} recipe={recipe} showChains={visible.length > 1}
          chainTarget={id => targets.get(id) ?? ""} onOnSite={onOnSite} onOpenChain={openChain} onPlan={createChain}
          onLater={(item, on) => setFlag([item], "later", on)} />
      )}

      <div className="flex items-center gap-3 mt-2">
        <h2 className="text-lg font-bold">Chains</h2>
        <label className="text-xs text-gray-400 flex items-center gap-1.5">
          <input type="checkbox" checked={hidePresent} onChange={e => setHidePresent(e.target.checked)} />
          Vorhandenes ausblenden
        </label>
      </div>
      {chains !== null && own.length === 0 && (
        <div className="text-gray-500 text-sm p-4 bg-panel border border-panelborder rounded-lg text-center">
          Noch keine Chains auf diesem Planeten. „+ Neue Chain“ legt eine an und zerlegt sie gleich.
        </div>
      )}
      {visible.map(c => (
        <ChainCard key={c.id} chain={c} summary={data?.chains.find(s => s.id === c.id)} surface={planet}
          items={items} recipe={recipe} hidePresent={hidePresent} canBreakdown={complete} revision={revision} focus={focus}
          expanded={expanded[c.id] ?? false} onExpand={o => setExpanded(e => ({ ...e, [c.id]: o }))}
          onChanged={refresh} onUpdate={d => updateChain(c.id, d)} onDelete={() => deleteChain(c.id)}
          onOnSite={onOnSite} onError={setError} />
      ))}
    </div>
  );
}

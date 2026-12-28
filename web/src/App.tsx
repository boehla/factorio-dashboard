import { useEffect, useState } from "react";
import { useSnapshots } from "./lib/useSnapshots";
import {
  PowerPanel, AlertsPanel, RobotsPanel, ResearchPanel,
  MachinesPanel, ResourcesPanel, ProductionPanel
} from "./components/Panels";
import { ShortagesPanel } from "./components/ShortagesPanel";
import { BottleneckPage } from "./components/BottleneckPage";
import { PlatformsPanel } from "./components/PlatformsPanel";
import { FluidsPanel } from "./components/FluidsPanel";
import { TrainsPanel } from "./components/TrainsPanel";
import { StoragePanel } from "./components/StoragePanel";
import { ProducingItemsGraph } from "./components/ProducingItemsGraph";
import { BlueprintPage } from "./components/BlueprintPage";
import { SupplyChainPlanner } from "./components/SupplyChainPlanner";
import { useNames } from "./lib/names";

const VIEWS = [
  ["bottlenecks", "Engpässe"], ["details", "Details"], ["graph", "Item-Graph"], ["planner", "Planner"], ["blueprints", "Blueprints"]
] as const;
type View = typeof VIEWS[number][0];
// Plattformen haengen an keiner Oberflaeche, teilen sich aber die Auswahlleiste
// mit den Planeten — deshalb hier als Pseudo-Planet gefuehrt.
const PLATFORMS = "platforms";

export default function App() {
  const { snaps, connected } = useSnapshots();
  useNames();
  const [planet, setPlanet] = useState("nauvis");
  const [view, setView] = useState<View>("bottlenecks");
  // Nur Oberflaechen, die es im Save gibt. Bei einer einzigen gibt es nichts auszuwaehlen.
  const surfaces = (snaps.meta?.surfaces ?? ["nauvis"]) as string[];
  const tabs = view === "details" && (snaps.platforms?.platforms ?? []).length > 0 ? [...surfaces, PLATFORMS] : surfaces;
  const [audit, setAudit] = useState<any[]>([]);
  const [autoResearch, setAutoResearch] = useState(false);

  useEffect(() => {
    const load = () => fetch("/api/research/audit").then(r => r.json()).then(setAudit).catch(() => {});
    load();
    const id = setInterval(load, 10000);
    return () => clearInterval(id);
  }, []);

  // Die blanken Job-Keys (snaps.production) werden im Collector pro Surface
  // ueberschrieben und zeigen den zuletzt gepollten Planeten — nicht den hier
  // gewaehlten. Deshalb ueberall die surface-qualifizierten Keys; sie werden im
  // selben Durchlauf publiziert, kommen also nie spaeter. Kein Fallback: fehlt
  // der Planet im Save, ist "keine Daten" richtiger als fremde Daten.
  // production und assemblers muessen zudem vom selben Planeten stammen —
  // ProductionPanel filtert mit den aktiv eingestellten Rezepten des Snapshots.
  const production = snaps[`production@${planet}`];
  const assemblers = snaps[`assemblers@${planet}`];

  const toggleResearch = (v: boolean) => {
    fetch(`/api/research/toggle?enabled=${v}`, { method: "POST" })
      .then(r => r.json()).then(d => setAutoResearch(d.enabled)).catch(() => {});
  };

  // Der Graph soll den Viewport fuellen: dort schmaleres Padding, kein Scroll
  // und die Hoehe kommt aus flex-1 statt aus einem geschaetzten calc().
  const isGraph = view === "graph";

  return (
    <div className={`flex flex-col ${isGraph
      ? "h-screen overflow-hidden p-2 gap-2" : "min-h-screen p-3 gap-3"}`}>
      <header className="flex flex-wrap items-center justify-between gap-2">
        <h1 className="text-lg font-bold">Factorio Dashboard</h1>
        <div className="flex items-center gap-2">
          <div className="flex flex-wrap gap-1">
            {VIEWS.map(([v, label]) => (
              <button key={v} onClick={() => { setView(v); if(planet === PLATFORMS) setPlanet("nauvis"); }}
                aria-current={view === v ? "page" : undefined}
                className={`px-3 py-1 rounded text-sm ${view === v ? "bg-panelborder" : "bg-panel"}`}>
                {label}
              </button>
            ))}
          </div>
          <span className={`text-xs px-2 py-0.5 rounded ${connected ? "bg-ok/20 text-ok" : "bg-crit/20 text-crit"}`}>
            {connected ? "live" : "getrennt"}
          </span>
        </div>
      </header>

      {tabs.length > 1 && <nav className="flex gap-1">
        {tabs.map(p => (
          <button key={p} onClick={() => setPlanet(p)}
            className={`px-3 py-1 rounded text-sm capitalize ${planet === p ? "bg-panelborder" : "bg-panel"}`}>
            {p === PLATFORMS ? "Plattformen" : p}
          </button>
        ))}
      </nav>}

      {view === "bottlenecks" ? (
        <BottleneckPage report={snaps[`bottlenecks@${planet}`]} problems={snaps.problems} surface={planet} />
      ) : isGraph ? (
        <ProducingItemsGraph planet={planet} production={production} assemblers={assemblers} />
      ) : view === "planner" ? (
        <SupplyChainPlanner planet={planet} />
      ) : view === "blueprints" ? (
        <BlueprintPage planet={planet} />
      ) : planet === PLATFORMS ? (
        <PlatformsPanel data={snaps.platforms} />
      ) : (
        <>
          <div className="grid grid-cols-1 md:grid-cols-4 gap-3">
            <PowerPanel data={snaps.power} />
            <ResearchPanel audit={audit} enabled={autoResearch} onToggle={toggleResearch}
              state={snaps[`research_state@${planet}`] ?? snaps.research_state} production={production} />
            <AlertsPanel trains={snaps.trains_derived ?? snaps.trains} stall={snaps.stall}
              power={snaps.power} alerts={snaps.alerts} />
            <RobotsPanel data={snaps.logistics} />
          </div>

          <ShortagesPanel assemblers={assemblers} />

          <MachinesPanel data={assemblers} />

          <div className="grid grid-cols-1 md:grid-cols-2 gap-3">
            <ResourcesPanel data={snaps[`resources@${planet}`]} />
            <ProductionPanel data={production} assemblers={assemblers} />
          </div>

          <div className="grid grid-cols-1 md:grid-cols-3 gap-3">
            <FluidsPanel data={snaps[`fluids@${planet}`]} production={production} />
            <TrainsPanel data={snaps[`stations@${planet}`]}
              trains={snaps.trains_derived ?? snaps.trains} />
            <StoragePanel logistics={snaps[`logistics@${planet}`]}
              containers={snaps[`containers@${planet}`]} />
          </div>
        </>
      )}
    </div>
  );
}

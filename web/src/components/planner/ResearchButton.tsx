import { useState } from "react";
import { startResearch, useResearchQueue } from "../../lib/research";
import { techName } from "../../lib/names";

/** Startet die nächste fehlende Forschung oder reiht sie ein. `techs` steht in der Reihenfolge, in der geforscht werden muss. */
export function ResearchButton({ techs, withName }: { techs: string[]; withName?: boolean }) {
  const research = useResearchQueue();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<{ tech: string; text: string } | null>(null);
  if(!research || techs.length === 0) return null;
  const next = techs.find(t => !research.queue.includes(t));
  if(!next) return <span className="text-ok whitespace-nowrap">{techs.includes(research.queue[0]) ? "wird erforscht" : "ist eingereiht"}</span>;
  const start = async () => {
    setBusy(true);
    const text = await startResearch(next);
    setError(text ? { tech: next, text } : null);
    setBusy(false);
  };
  return (
    <>
      <button className="px-1.5 rounded border border-sky-700 text-sky-300 hover:bg-sky-900 disabled:opacity-40 whitespace-nowrap"
        disabled={busy || !research.canWrite} onClick={start}
        title={!research.canWrite ? "Dafür muss im Dashboard RCON eingerichtet sein."
          : research.queue.length > 0 ? `Hängt ${techName(next)} an die Warteschlange an` : `Startet ${techName(next)}`}>
        {withName || techs.length > 1 ? `${techName(next)} ` : ""}{research.queue.length > 0 ? "einreihen" : "erforschen"}
      </button>
      {error?.tech === next && <span role="status" className="text-warn">{error.text}</span>}
    </>
  );
}

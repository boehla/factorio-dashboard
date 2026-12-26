import { useStored } from "../../lib/planner";

/** Klappbarer Abschnitt; merkt sich, ob er offen war. */
export function Section({ id, title, count, hint, color, defaultOpen = true, children }:
  { id: string; title: string; count: number; hint?: string; color: string; defaultOpen?: boolean;
    children: React.ReactNode }) {
  const [open, setOpen] = useStored(`fdash-planner-section-${id}`, defaultOpen);
  if(count === 0) return null;
  return (
    <section className="bg-panel border border-panelborder rounded-lg overflow-hidden">
      <button onClick={() => setOpen(!open)} aria-expanded={open}
        className="w-full flex items-baseline gap-2 px-3 py-2 text-left hover:bg-white/5">
        <span className="text-xs text-gray-500 w-3">{open ? "▼" : "▶"}</span>
        <span className={`text-sm font-semibold ${color}`}>{title}</span>
        <span className="text-sm tabular-nums">{count}</span>
        {hint && <span className="text-xs text-gray-500 truncate">{hint}</span>}
      </button>
      {open && <div className="border-t border-panelborder divide-y divide-panelborder/60">{children}</div>}
    </section>
  );
}

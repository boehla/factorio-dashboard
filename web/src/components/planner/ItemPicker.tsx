import { useRef, useState } from "react";
import { ItemIcon } from "../ItemIcon";
import { SearchInput } from "../SearchInput";
import { Popover } from "./Popover";
import { byLength, itemMatches, itemName } from "../../lib/names";
import { GameName } from "../GameName";

/** Knopf, der eine Itemsuche oeffnet. */
export function ItemPicker({ items, label, className, title, onPick }:
  { items: string[]; label: React.ReactNode; className?: string; title?: string; onPick: (item: string) => void }) {
  const button = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");

  const hits = query.trim() === "" ? [] : items.filter(n => itemMatches(n, query))
    .sort(byLength(itemName)).slice(0, 40);
  const pick = (item: string) => { onPick(item); setOpen(false); setQuery(""); };

  return (
    <>
      <button ref={button} title={title} onClick={() => setOpen(!open)}
        className={className ?? "px-2 py-0.5 rounded text-xs bg-panelborder hover:bg-gray-600"}>
        {label}
      </button>
      {open && button.current && (
        <Popover anchor={button.current} onClose={() => setOpen(false)} className="w-72 p-1.5 text-xs">
          <SearchInput value={query} onChange={setQuery} placeholder="Item suchen…" className="w-full" autoFocus
            onEnter={() => { if(hits[0]) pick(hits[0]); }} />
          <div className="max-h-72 overflow-y-auto mt-1">
            {query.trim() !== "" && hits.length === 0 && <div className="px-1 py-1 text-gray-500">Nichts gefunden.</div>}
            {hits.map(n => (
              <button key={n} onClick={() => pick(n)}
                className="w-full flex items-center text-left px-1 py-0.5 rounded hover:bg-gray-700">
                <ItemIcon name={n} size={18} /><span className="truncate"><GameName id={n} /></span>
              </button>
            ))}
          </div>
        </Popover>
      )}
    </>
  );
}

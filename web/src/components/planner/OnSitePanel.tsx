import { useState } from "react";
import type { ItemFlag } from "../../lib/types";
import { ItemIcon } from "../ItemIcon";
import { ItemPicker } from "./ItemPicker";
import { itemName } from "../../lib/names";

const button = "px-1.5 rounded text-xs border border-panelborder text-gray-400 hover:text-gray-100 hover:bg-gray-700";

/** Items, die immer vor Ort entstehen (Wasser, Schlamm, Erde) und deshalb nie offen sind. */
export function OnSitePanel({ onSite, suggestions, items, onFlag }:
  { onSite: string[]; suggestions: { item: string; machines: number }[]; items: string[];
    onFlag: (items: string[], flag: ItemFlag, on: boolean) => void }) {
  const [all, setAll] = useState(false);
  const shown = all ? suggestions : suggestions.slice(0, 12);
  return (
    <div className="bg-panel border border-panelborder rounded-lg p-3 flex flex-col gap-3 text-sm">
      <div>
        <div className="flex items-center gap-2 mb-1.5">
          <span className="font-semibold">On-site</span>
          <span className="text-xs text-gray-500">gilt in allen Chains dieses Planeten als vorhanden</span>
          <ItemPicker items={items} label="+ Item" onPick={i => onFlag([i], "onsite", true)} />
        </div>
        <div className="flex flex-wrap gap-1.5">
          {onSite.length === 0 && <span className="text-xs text-gray-500">Noch nichts eingetragen.</span>}
          {onSite.map(i => (
            <span key={i} className="flex items-center text-xs bg-black/30 border border-panelborder rounded pl-1.5">
              <ItemIcon name={i} size={16} />{itemName(i)}
              <button className="px-1.5 py-0.5 text-gray-500 hover:text-crit" title={`${itemName(i)} entfernen`}
                onClick={() => onFlag([i], "onsite", false)}>×</button>
            </span>
          ))}
        </div>
      </div>
      {suggestions.length > 0 && (
        <div>
          <div className="flex items-center gap-2 mb-1.5">
            <span className="font-semibold">Vorschläge</span>
            <span className="text-xs text-gray-500">viele Maschinen, keine Zugstation, wird woanders verbraucht</span>
            <button className={button} onClick={() => onFlag(shown.map(s => s.item), "onsite", true)}>
              {shown.length} gezeigte übernehmen
            </button>
          </div>
          <div className="flex flex-wrap gap-1.5">
            {shown.map(s => (
              <span key={s.item} className="flex items-center text-xs border border-dashed border-gray-600 rounded pl-1.5">
                <ItemIcon name={s.item} size={16} />{itemName(s.item)}
                <span className="text-gray-500 pl-1.5">{s.machines} Maschinen</span>
                <button className="px-1.5 py-0.5 text-ok hover:bg-gray-700" title={`${itemName(s.item)} ist on-site`}
                  onClick={() => onFlag([s.item], "onsite", true)}>✓</button>
                <button className="px-1.5 py-0.5 text-gray-500 hover:text-crit" title="Nicht mehr vorschlagen"
                  onClick={() => onFlag([s.item], "dismissed", true)}>×</button>
              </span>
            ))}
            {suggestions.length > 12 && (
              <button className={button} onClick={() => setAll(!all)}>
                {all ? "weniger" : `${suggestions.length - 12} weitere`}
              </button>
            )}
          </div>
        </div>
      )}
    </div>
  );
}

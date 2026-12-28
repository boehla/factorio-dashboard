import { useState } from "react";
import type { SupplyNode, SupplyNodeState, SupplyStatus } from "../../lib/types";
import { count, nodesFromRecipe, num, perSec, updateAt, type RecipeInfo } from "../../lib/planner";
import { ItemIcon } from "../ItemIcon";
import { ResearchButton } from "./ResearchButton";
import { RecipePicker, RecipeName } from "./RecipePicker";
import { itemName, techName } from "../../lib/names";

const STATUS: Record<SupplyStatus, { label: string; cls: string }> = {
  train: { label: "am Zug", cls: "text-emerald-500" },
  onsite: { label: "on-site", cls: "text-emerald-500" },
  running: { label: "läuft lokal, nicht am Zug", cls: "text-sky-400" },
  ignored: { label: "ignoriert", cls: "text-gray-500" },
  ref: { label: "wie oben", cls: "text-gray-400" },
  ready: { label: "jetzt baubar", cls: "text-ok" },
  waiting: { label: "wartet", cls: "text-warn" },
  research: { label: "braucht Forschung", cls: "text-sky-300" },
  mine: { label: "Erzfeld erschließen", cls: "text-ok" },
  open: { label: "Rezept offen", cls: "text-crit" }
};

const present = (s: SupplyStatus | undefined) => s === "train" || s === "onsite" || s === "ignored";
export const nodeId = (chain: number, path: string) => `chain-${chain}-${path}`;

interface TreeProps {
  chainId: number;
  surface: string;
  hidePresent: boolean;
  isOpen: (path: string, n: SupplyNode) => boolean;
  setOpen: (path: string, open: boolean) => void;
  onJump: (path: string) => void;
  onChange: (change: (nodes: SupplyNode[]) => SupplyNode[]) => void;
  onOnSite: (item: string) => void;
  recipe: (name: string) => RecipeInfo | undefined;
}

function detail(s: SupplyNodeState): string {
  switch(s.status) {
    case "train": return count(s.stations, "Station", "Stationen");
    case "running": return count(s.machines, "Maschine", "Maschinen");
    case "waiting": return `auf ${count(s.missing.length, "Item", "Items")}`;
    case "research": return s.techs.length > 0 ? techName(s.techs[s.techs.length - 1]) : "";
    case "open": return s.reason === "burnt" ? `entsteht beim Verbrennen von ${s.note && itemName(s.note)}`
      : s.reason === "unreachable" ? "braucht späteres Science Pack oder ist gesperrt"
      : s.reason === "no_recipe" ? "kein Rezept bekannt" : "";
    default: return "";
  }
}

function Row({ node, path, ...t }: { node: SupplyNode; path: number[] } & TreeProps) {
  const key = path.join(".");
  const s = node.state ?? null;
  const status = s?.status ?? "open";
  const st = STATUS[status];
  const open = t.isOpen(key, node);
  const ref = status === "ref";
  const change = (f: (n: SupplyNode) => SupplyNode | null) => t.onChange(nodes => updateAt(nodes, path, f));
  const [hover, setHover] = useState(false);
  const label = node.childRecipe ? null : ref ? "anderes Rezept" : "Rezept wählen";

  return (
    <div>
      <div id={nodeId(t.chainId, key)} onMouseEnter={() => setHover(true)} onMouseLeave={() => setHover(false)}
        style={{ paddingLeft: (path.length - 1) * 18 }}
        className="flex items-center gap-1.5 min-h-6 rounded hover:bg-white/5 text-xs whitespace-nowrap">
        {node.children.length > 0
          ? <button className="w-4 text-gray-500 hover:text-gray-200" aria-label={open ? "zuklappen" : "aufklappen"}
              onClick={() => t.setOpen(key, !open)}>{open ? "▼" : "▶"}</button>
          : <span className="w-4" />}
        <span className="flex items-center">
          <ItemIcon name={node.itemName} size={18} />
          <span className={`text-sm ${present(status) ? "text-gray-400" : ""}`} title={node.itemName}>{itemName(node.itemName)}</span>
        </span>
        <span className="text-gray-500 tabular-nums" title="Menge pro Herstellung">{num(node.amountPerCraft)}×</span>
        {s?.requiredPerMin != null && s.requiredPerMin > 0 && <span className="tabular-nums">{perSec(s.requiredPerMin)}</span>}
        {ref && s
          ? <button className="text-gray-400 hover:text-gray-100 underline decoration-dotted underline-offset-2"
              title="Zur Stelle springen, an der das Item zerlegt ist" onClick={() => t.onJump(s.refPath ?? "")}>
              {s.refPath === "" ? "Zielitem der Chain" : "wie oben"}
            </button>
          : <span className={st.cls} title={status === "waiting" ? s?.missing.map(itemName).join("\n") : s?.techs.map(techName).join("\n")}>
              {st.label}{s && detail(s) && ` · ${detail(s)}`}
            </span>}
        {status === "research" && s && <ResearchButton techs={s.techs} />}
        {s?.cycle && <span className="text-gray-500" title="Das Item steckt in seiner eigenen Kette">braucht Startmenge</span>}
        {status !== "ignored" && !present(status) && (
          <>
            {node.childRecipe && node.childRecipe !== node.itemName &&
              <RecipeName name={node.childRecipe} info={t.recipe(node.childRecipe)} className="text-gray-400" />}
            {status !== "running" || node.childRecipe
              ? <RecipePicker item={node.itemName} surface={t.surface} current={node.childRecipe}
                  label={label ?? "Rezept"}
                  className={`px-1.5 rounded border ${status === "open" ? "border-warn/60 text-warn"
                    : "border-panelborder text-gray-500"} hover:bg-gray-700 hover:text-gray-100`}
                  onPick={r => change(n => ({
                    ...n, childRecipe: r.name, children: nodesFromRecipe(r.ingredients),
                    // An einer Verweisstelle gilt die Wahl nur hier, sonst fuer alle Verweise.
                    origin: ref || n.origin === "detached" ? "detached" : "manual"
                  }))}
                  onClear={() => change(n => ({ ...n, childRecipe: null, children: [], origin: "manual" }))}
                  clearLabel={node.origin === "detached" ? "wieder wie oben" : undefined} />
              : null}
            {node.childRecipe && node.origin === "manual" && <span className="text-gray-600" title="Beim Zerlegen bleibt dieses Rezept">selbst gewählt</span>}
            {node.origin === "detached" && <span className="text-gray-500">nur hier</span>}
          </>
        )}
        <span className={`ml-auto pl-3 flex gap-2 text-gray-500 ${hover ? "" : "opacity-0 focus-within:opacity-100"}`}>
          {!present(status) && <button className="hover:text-gray-100" onClick={() => t.onOnSite(node.itemName)}
            title="Entsteht immer vor Ort und gilt ab jetzt überall als vorhanden">on-site</button>}
          <button className="hover:text-gray-100" title="Nur an dieser Stelle"
            onClick={() => change(n => ({ ...n, source: n.source === "ignore" ? "local" : "ignore" }))}>
            {node.source === "ignore" ? "nicht mehr ignorieren" : "ignorieren"}
          </button>
          {s?.added && <button className="hover:text-crit" onClick={() => change(() => null)}>entfernen</button>}
        </span>
      </div>
      {open && <Rows nodes={node.children} base={path} {...t} />}
    </div>
  );
}

export function Rows({ nodes, base, ...t }: { nodes: SupplyNode[]; base: number[] } & TreeProps) {
  // Beim Ausblenden muss der Index der urspruenglichen Liste erhalten bleiben,
  // sonst aendert ein Klick die falsche Stelle.
  return <>{nodes.map((n, i) => t.hidePresent && present(n.state?.status) ? null
    : <Row key={i} node={n} path={[...base, i]} {...t} />)}</>;
}

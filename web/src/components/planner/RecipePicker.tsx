import { useEffect, useRef, useState } from "react";
import type { RecipeIo, RecipeOption, RecipeTier } from "../../lib/types";
import { count, num, plannerApi, type RecipeInfo } from "../../lib/planner";
import { ItemIcon } from "../ItemIcon";
import { SearchInput } from "../SearchInput";
import { ResearchButton } from "./ResearchButton";
import { Popover } from "./Popover";
import { itemName, recipeMatches, recipeName, techName } from "../../lib/names";
import { GameName } from "../GameName";

const TIER: Record<RecipeTier, { label: string; cls: string }> = {
  available: { label: "freigeschaltet", cls: "text-ok" },
  researchable: { label: "erforschbar", cls: "text-sky-400" },
  out_of_reach: { label: "braucht späteres Science Pack", cls: "text-gray-500" },
  locked: { label: "gesperrt oder nicht wählbar", cls: "text-gray-500" }
};

function IoList({ title, ios }: { title: string; ios: RecipeIo[] }) {
  return (
    <div className="min-w-0">
      <div className="text-[10px] uppercase tracking-wide text-gray-500">{title}</div>
      {ios.length === 0 && <div className="text-gray-500">nichts</div>}
      {ios.map((io, i) => (
        <div key={i} className="flex items-center whitespace-nowrap">
          <span className="w-12 pr-1.5 text-right tabular-nums text-gray-400">{num(io.amount)}</span>
          <ItemIcon name={io.name} size={18} />
          <span title={io.name}>{itemName(io.name)}</span>
        </div>
      ))}
    </div>
  );
}

export function RecipeCard({ recipe }: { recipe: RecipeInfo & Partial<RecipeOption> }) {
  const tier = recipe.tier ? TIER[recipe.tier] : null;
  return (
    <div className="text-xs p-2 flex flex-col gap-2">
      <div>
        <div className="font-semibold"><GameName id={recipe.name} of={recipeName} /></div>
        <div className="text-gray-500">
          {num(recipe.energy)} s{recipe.category ? ` · ${recipe.category}` : ""}
          {recipe.machineCount ? ` · läuft in ${recipe.machineCount} Maschinen` : ""}
        </div>
        {tier && <div className={tier.cls}>{tier.label}</div>}
      </div>
      <IoList title="Input" ios={recipe.ingredients} />
      <IoList title="Output" ios={recipe.products} />
      {recipe.techs && recipe.techs.length > 0 && (
        <div>
          <div className="text-[10px] uppercase tracking-wide text-gray-500">
            Fehlende Forschung ({recipe.techs.length})
          </div>
          {recipe.techs.slice(-6).map(t => <div key={t} title={t}>{techName(t)}</div>)}
          {recipe.techs.length > 6 && <div className="text-gray-500">und {recipe.techs.length - 6} davor</div>}
          {recipe.tier === "researchable" && <div className="mt-1 flex flex-col items-start gap-1"><ResearchButton techs={recipe.techs} withName /></div>}
        </div>
      )}
    </div>
  );
}

/** Rezeptname, der beim Hovern Input und Output zeigt. */
export function RecipeName({ name, info, className }:
  { name: string; info?: RecipeInfo & Partial<RecipeOption>; className?: string }) {
  const [anchor, setAnchor] = useState<HTMLElement | null>(null);
  return (
    <>
      <span className={`underline decoration-dotted decoration-gray-600 underline-offset-2 ${className ?? ""}`}
        onMouseEnter={e => setAnchor(e.currentTarget)} onMouseLeave={() => setAnchor(null)}>
        <GameName id={name} of={recipeName} />
      </span>
      {anchor && info && <Popover anchor={anchor} passive><RecipeCard recipe={info} /></Popover>}
    </>
  );
}

/** Was ohne „alle zeigen“ in der Liste steht. */
export const isUsual = (r: RecipeOption, current: string | null) =>
  r.standard || r.name === current || (!r.disposal && r.tier !== "locked");

export function RecipeBadges({ recipe: r }: { recipe: RecipeOption }) {
  return (
    <span className="ml-auto pl-3 flex gap-2 shrink-0">
      {r.standard && <span className="text-gray-300">Standard</span>}
      {r.machineCount > 0 && <span className="text-ok">{r.machineCount} laufen</span>}
      {r.tier !== "available" && <span className={TIER[r.tier].cls}>
        {r.tier === "researchable" ? count(r.techs.length, "Forschung", "Forschungen") : r.tier === "locked" ? "gesperrt" : "später"}
      </span>}
      {r.byproduct && <span className="text-gray-500">Nebenprodukt</span>}
    </span>
  );
}

/** Rezeptwahl fuer ein Item: Liste links, das Rezept unter der Maus rechts. */
export function RecipePicker({ item, surface, current, label, className, onPick, onClear, clearLabel }:
  { item: string; surface: string; current: string | null; label: string; className?: string;
    onPick: (r: RecipeOption) => void; onClear?: () => void; clearLabel?: string }) {
  const button = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const [recipes, setRecipes] = useState<RecipeOption[] | null>(null);
  const [failed, setFailed] = useState(false);
  const [hover, setHover] = useState<RecipeOption | null>(null);
  const [all, setAll] = useState(false);
  const [query, setQuery] = useState("");

  useEffect(() => {
    if(!open) return;
    // Eine spaete Antwort fuer ein inzwischen anderes Item darf nichts anzeigen.
    let stale = false;
    setRecipes(null); setHover(null); setFailed(false); setAll(false); setQuery("");
    plannerApi.recipes(item, surface)
      .then(r => { if(!stale) setRecipes(r); })
      .catch(() => { if(!stale) setFailed(true); });
    return () => { stale = true; };
  }, [open, item, surface]);

  const usual = (r: RecipeOption) => isUsual(r, current);
  const list = recipes ?? [];
  const pool = list.filter(r => all || usual(r));
  const hidden = list.filter(r => !usual(r)).length;
  const shown = pool.filter(r => recipeMatches(r.name, query));
  const preview = hover ?? list.find(r => r.name === current) ?? shown[0];

  return (
    <>
      <button ref={button} onClick={() => setOpen(!open)}
        className={className ?? "text-xs px-1.5 rounded border border-panelborder bg-black/30 hover:bg-gray-700"}>
        {label}
      </button>
      {open && button.current && (
        <Popover anchor={button.current} onClose={() => setOpen(false)}>
          <div className="flex flex-col sm:flex-row text-xs">
            <div className="w-80 max-w-[90vw] flex flex-col">
              {pool.length > 8 && (
                <div className="p-1.5"><SearchInput value={query} onChange={setQuery} className="w-full" /></div>
              )}
              <div className="max-h-80 overflow-y-auto py-1">
                {failed && <div className="px-2 py-1 text-crit">Rezepte konnten nicht geladen werden.</div>}
                {!failed && recipes === null && <div className="px-2 py-1 text-gray-500">lädt…</div>}
                {recipes !== null && shown.length === 0 && <div className="px-2 py-1 text-gray-500">Keine Rezepte.</div>}
                {shown.map(r => (
                  <button key={r.name}
                    onMouseEnter={() => setHover(r)} onFocus={() => setHover(r)}
                    onClick={() => { onPick(r); setOpen(false); }}
                    className={`w-full flex items-center px-2 py-1 text-left hover:bg-gray-700
                      ${r.name === current ? "bg-gray-800" : ""}
                      ${r.tier === "available" || r.tier === "researchable" ? "" : "text-gray-500"}`}>
                    <span className="truncate" title={r.name}><GameName id={r.name} of={recipeName} /></span>
                    <RecipeBadges recipe={r} />
                  </button>
                ))}
              </div>
              <div className="flex justify-between border-t border-gray-700 px-2 py-1 text-gray-400">
                {hidden > 0
                  ? <button className="hover:text-gray-200" onClick={() => setAll(!all)}
                      title="Recycling, Fässer, Vernichtung und gesperrte Varianten">
                      {all ? "weniger zeigen" : `alle zeigen (+${hidden})`}
                    </button>
                  : <span />}
                {onClear && current && (
                  <button className="hover:text-gray-200" onClick={() => { onClear(); setOpen(false); }}>
                    {clearLabel ?? "Rezept entfernen"}
                  </button>
                )}
              </div>
            </div>
            {preview && (
              <div className="min-w-56 max-h-96 overflow-y-auto border-t sm:border-t-0 sm:border-l border-gray-700">
                <RecipeCard recipe={preview} />
              </div>
            )}
          </div>
        </Popover>
      )}
    </>
  );
}

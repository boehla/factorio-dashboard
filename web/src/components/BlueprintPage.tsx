import { useEffect, useMemo, useState } from "react";
import type { RecipeOption } from "../lib/types";
import { plannerApi, useRecipeLookup, useStored } from "../lib/planner";
import { ItemIcon } from "./ItemIcon";
import { SearchInput } from "./SearchInput";
import { BlueprintPanel } from "./planner/BlueprintDialog";
import { SavedBlueprints } from "./planner/SavedBlueprints";
import { isUsual, RecipeBadges, RecipeCard } from "./planner/RecipePicker";
import { bothNames, byLength, itemMatches, itemName, recipeMatches, recipeName, useNames } from "../lib/names";
import { GameName } from "./GameName";

const MOST_ITEMS = 150;
const MOST_RECIPES = 60;
const MOST_RECENT = 12;

/** Ohne Rezept gilt das erste der Liste, das ist das übliche. */
interface Selection { item: string; recipe: string | null }

/** Blueprints für jedes Item und Rezept, unabhängig von Chains und Bauliste. */
export function BlueprintPage({ planet }: { planet: string }) {
  const [selected, setSelected] = useStored<Selection | null>("fdash-blueprints-selected", null);
  const [recent, setRecent] = useStored<string[]>("fdash-blueprints-recent", []);
  const [query, setQuery] = useState("");
  const { recipes, products } = useRecipeLookup();
  const names = useNames();

  const searching = query.trim() !== "";
  const items = useMemo(() => searching ? products.filter(n => itemMatches(n, query)).sort(byLength(itemName)) : products,
    [products, query, searching]);
  // Rezepte, die wie ihr Produkt heißen, stehen schon als Item da.
  const named = useMemo(() => !searching ? [] : recipes
    .filter(r => r.products.length > 0 && !r.products.some(p => p.name === r.name) && recipeMatches(r.name, query))
    .sort((a, b) => byLength(recipeName)(a.name, b.name)), [recipes, query, searching, names]);

  const pick = (item: string, recipe: string | null = null) => {
    setSelected({ item, recipe });
    setRecent(r => [item, ...r.filter(x => x !== item)].slice(0, MOST_RECENT));
  };
  const pickFirst = () => {
    if(items[0]) pick(items[0]);
    else if(named[0]) pick(named[0].products[0].name, named[0].name);
  };

  const row = (key: string, icon: string, id: string, of: (id: string) => string, on: boolean, onClick: () => void) => (
    <button key={key} onClick={onClick} title={bothNames(id, of)} aria-pressed={on}
      className={`w-full flex items-center text-left text-sm px-1.5 py-0.5 rounded hover:bg-gray-700 ${on ? "bg-panelborder" : ""}`}>
      <ItemIcon name={icon} size={20} /><span className="truncate"><GameName id={id} of={of} /></span>
    </button>
  );
  const itemRow = (name: string) => row(name, name, name, itemName, selected?.item === name, () => pick(name));
  const heading = (text: string) => <div className="px-1.5 pt-2 pb-0.5 text-xs text-gray-400">{text}</div>;
  const more = (n: number) => n > 0 && <div className="px-1.5 py-1 text-xs text-gray-500">und {n} weitere, such genauer</div>;

  return (
    <div className="grid grid-cols-1 md:grid-cols-[17rem_minmax(0,1fr)] gap-3 items-start">
      <div className="bg-panel border border-panelborder rounded-lg p-2 md:sticky md:top-3">
        <SearchInput value={query} onChange={setQuery} placeholder="Item oder Rezept suchen…" className="w-full" onEnter={pickFirst} />
        <div className="mt-1 max-h-64 md:max-h-[calc(100vh-9rem)] overflow-y-auto">
          {!searching && recent.length > 0 && <>{heading("Zuletzt benutzt")}{recent.map(itemRow)}</>}
          {items.length > 0 && heading(searching ? "Items" : "Alle Items")}
          {items.slice(0, MOST_ITEMS).map(itemRow)}
          {more(items.length - MOST_ITEMS)}
          {named.length > 0 && heading("Rezepte")}
          {named.slice(0, MOST_RECIPES).map(r => row(`recipe:${r.name}`, r.products[0].name, r.name, recipeName, selected?.recipe === r.name,
            () => pick(r.products[0].name, r.name)))}
          {more(named.length - MOST_RECIPES)}
          {products.length === 0 && <div className="px-1.5 py-1 text-xs text-gray-500">Die Rezepte sind noch nicht da.</div>}
          {searching && items.length + named.length === 0 && products.length > 0 &&
            <div className="px-1.5 py-1 text-xs text-gray-500">Nichts gefunden.</div>}
        </div>
      </div>
      <div className="flex flex-col gap-3 min-w-0">
      <SavedBlueprints surface={planet} onPick={pick} />
      {selected
        ? <ItemBlueprint key={`${planet}|${selected.item}`} surface={planet} item={selected.item} wanted={selected.recipe}
            onRecipe={recipe => setSelected({ item: selected.item, recipe })} />
        : <div className="text-gray-400 text-sm p-4 bg-panel border border-panelborder rounded-lg">
            Wähle links ein Item oder Rezept, dann entsteht hier der Blueprint dafür.
          </div>}
      </div>
    </div>
  );
}

/** Rezeptwahl für ein Item und darunter der Block. */
function ItemBlueprint({ surface, item, wanted, onRecipe }:
  { surface: string; item: string; wanted: string | null; onRecipe: (recipe: string) => void }) {
  const [options, setOptions] = useState<RecipeOption[] | null>(null);
  const [failed, setFailed] = useState(false);
  const [all, setAll] = useState(false);

  useEffect(() => {
    let stale = false;
    plannerApi.recipes(item, surface)
      .then(r => { if(!stale) setOptions(r); })
      .catch(() => { if(!stale) setFailed(true); });
    return () => { stale = true; };
  }, [item, surface]);

  const box = "bg-panel border border-panelborder rounded-lg";
  if(failed) return <div className={`${box} p-4 text-sm text-crit`}>Rezepte konnten nicht geladen werden.</div>;
  if(options === null) return <div className={`${box} p-4 text-sm text-gray-400`}>lädt…</div>;
  const current = options.find(r => r.name === wanted) ?? options[0];
  if(!current) return <div className={`${box} p-4 text-sm text-gray-400`}>Für {itemName(item)} ist kein Rezept bekannt.</div>;
  const shown = options.filter(r => all || isUsual(r, current.name));
  const hidden = options.filter(r => !isUsual(r, current.name)).length;

  return (
    <div className="flex flex-col gap-3 min-w-0">
      <div className={`${box} flex flex-col sm:flex-row`}>
        <div className="flex-1 min-w-0 p-2">
          <div className="text-xs text-gray-400 px-2 pb-1">Rezept für {itemName(item)}</div>
          <div className="max-h-56 overflow-y-auto">
            {shown.map(r => (
              <button key={r.name} onClick={() => onRecipe(r.name)} aria-pressed={r === current}
                className={`w-full flex items-center px-2 py-1 rounded text-left text-xs hover:bg-gray-700 ${r === current ? "bg-panelborder" : ""}`}>
                <span className="truncate"><GameName id={r.name} of={recipeName} /></span>
                <RecipeBadges recipe={r} />
              </button>
            ))}
          </div>
          {hidden > 0 && (
            <button className="px-2 pt-1 text-xs text-gray-400 hover:text-gray-200" onClick={() => setAll(!all)}
              title="Recycling, Fässer, Vernichtung und gesperrte Varianten">
              {all ? "weniger zeigen" : `alle zeigen (+${hidden})`}
            </button>
          )}
        </div>
        <div className="sm:w-64 max-h-72 overflow-y-auto border-t sm:border-t-0 sm:border-l border-panelborder">
          <RecipeCard recipe={current} />
        </div>
      </div>
      <div className={`${box} p-3 text-sm`}>
        <BlueprintPanel key={current.name} surface={surface} item={item} recipes={[current.name]} />
      </div>
    </div>
  );
}

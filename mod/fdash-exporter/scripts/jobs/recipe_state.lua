-- Freigeschaltete Rezepte der Spieler-Force.
--
-- Welche Rezepte eine Technologie freischaltet, steht im Prototyp-Export. Das
-- reicht aber nicht, um zu wissen, was sich WIRKLICH bauen laesst: es gibt
-- Startrezepte ohne Technologie, und Skripte schalten Rezepte an der Forschung
-- vorbei um. Pyanodons macht das im grossen Stil — eine T.U.R.D.-Wahl ersetzt
-- ein Rezept durch eine Variante, die an keiner Technologie haengt, und
-- schaltet das alte ab. Verlaesslich ist nur LuaRecipe.enabled.
--
-- Gemeldet wird die Abweichung von der Forschung, nicht jedes Rezept einzeln:
--   verfuegbar = (Rezepte erforschter Technologien + extra) - locked
-- Gilt nur fuer sichtbare Rezepte; versteckte kommen hier nicht vor.
-- Das sind ein paar Kilobyte statt der vollen Liste mit tausenden Namen.
--
-- `researched` ist deshalb immer vollstaendig dabei — anders als in
-- research_state, wo die Liste nur gelegentlich mitgeht. Ohne sie waeren die
-- beiden anderen Listen nicht auswertbar.

local sweep = require("scripts.sweep")

local job = { name = "recipe_state", per_surface = false, interval = 3600 }

-- Namenslisten sind Prototypdaten: auf jedem Peer gleich, deshalb modul-lokal.
-- Versteckte Rezepte (Recycling, Entsorgung) kann niemand auswaehlen; schon der
-- Filter in der Engine spart auf Pyanodons knapp die Haelfte der Durchlaeufe.
local tech_names_cache = nil
local recipe_names_cache = nil

local function sorted_names(dict)
  local names = {}
  for name, _ in pairs(dict) do names[#names + 1] = name end
  table.sort(names)
  return names
end

local function tech_names()
  if not tech_names_cache then tech_names_cache = sorted_names(prototypes.technology) end
  return tech_names_cache
end

local function recipe_names()
  if not recipe_names_cache then
    recipe_names_cache = sorted_names(prototypes.get_recipe_filtered({ { filter = "hidden", invert = true } }))
  end
  return recipe_names_cache
end

function job.run(st, _si, budget)
  local force = game.forces.player
  if not force then return 0, nil end

  if not st.phase then
    st.phase = 1
    st.i = 0
    st.researched = {}
    st.unlocked = {}
    st.extra = {}
    st.locked = {}
  end

  -- ------------------------------------------------------ 1 Technologien
  if st.phase == 1 then
    local researched = st.researched
    local unlocked = st.unlocked
    local technologies = force.technologies
    local spent, done = sweep.array(st, tech_names(), budget, function(name)
      local t = technologies[name]
      if not (t and t.researched) then return end
      researched[#researched + 1] = name
      for _, effect in pairs(t.prototype.effects or {}) do
        if effect.type == "unlock-recipe" and effect.recipe then
          unlocked[effect.recipe] = true
        end
      end
    end)
    if done then
      st.phase = 2
      st.i = 0
    end
    return spent, nil
  end

  -- ---------------------------------------------------------- 2 Rezepte
  local unlocked = st.unlocked
  local extra = st.extra
  local locked = st.locked
  local recipes = force.recipes
  local spent, done = sweep.array(st, recipe_names(), budget, function(name)
    local r = recipes[name]
    if not r then return end
    if r.enabled then
      if not unlocked[name] then extra[#extra + 1] = name end
    elseif unlocked[name] then
      locked[#locked + 1] = name
    end
  end)
  if not done then return spent, nil end

  local payload = {
    researched = st.researched,
    extra = extra,
    locked = locked
  }
  st.phase = nil
  st.researched = nil
  st.unlocked = nil
  st.extra = nil
  st.locked = nil
  return spent, payload
end

return job

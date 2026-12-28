-- Maschinen je Rezept UND Standort.
--
-- assemblers.lua zaehlt ueber die ganze Karte. Fuer die Frage "woran haengt es"
-- ist das zu grob: 56 satte Plantagen am einen Ende der Karte verdecken, dass
-- der Block am anderen Ende hungert. Hier wird deshalb nach Kartenzellen
-- getrennt.
--
-- `done` ist die Summe von products_finished. Der Server bildet daraus die
-- Differenz zwischen zwei Durchlaeufen und damit die echte Auslastung; der
-- Mod muss sich nichts merken. Der Status allein taeuscht: eine Gruppe, in der
-- gerade alle Maschinen "working" sind, kann trotzdem nur 79 % schaffen.

local sweep = require("scripts.sweep")
local util = require("scripts.util")

local job = { name = "sites", per_surface = true, interval = 600 }

local TYPES = { "assembling-machine", "furnace", "rocket-silo", "mining-drill", "lab" }

local CELL = 64

local function bump(t, k, n)
  t[k] = (t[k] or 0) + (n or 1)
end

-- Prototyp-Ableitungen, deshalb Modul-Locals (siehe util.lua).
local recipe_products = {}
local function products_of(name)
  local list = recipe_products[name]
  if not list then
    list = {}
    local proto = prototypes.recipe[name]
    for _, p in pairs(proto and proto.products or {}) do
      if p.name then
        local amount = p.amount or ((p.amount_min or 0) + (p.amount_max or 0)) / 2
        list[#list + 1] = { name = p.name, amount = math.max(amount, 0.01) }
      end
    end
    recipe_products[name] = list
  end
  return list
end

local mined_products = {}
local function mined_from(name)
  local list = mined_products[name]
  if not list then
    list = {}
    local proto = prototypes.entity[name]
    local mp = proto and proto.mineable_properties
    for _, p in pairs(mp and mp.products or {}) do
      if p.name then list[#list + 1] = p.name end
    end
    mined_products[name] = list
  end
  return list
end

local function contents_into(have, inv)
  if not inv then return end
  for _, c in pairs(inv.get_contents()) do have[c.name] = (have[c.name] or 0) + c.count end
end

local function fluids_into(have, e)
  for i = 1, e.fluids_count do
    local f = e.get_fluid(i)
    if f and f.name then have[f.name] = (have[f.name] or 0) + f.amount end
  end
end

--- Greifarme, die diese Maschine beliefern.
local function feeders(e)
  local b = e.bounding_box
  local found = e.surface.find_entities_filtered{
    type = "inserter",
    area = { { b.left_top.x - 3, b.left_top.y - 3 }, { b.right_bottom.x + 3, b.right_bottom.y + 3 } }
  }
  local out = {}
  for _, ins in pairs(found) do
    if ins.drop_target == e and ins.pickup_target then out[#out + 1] = ins.pickup_target end
  end
  return out
end

--- Fehlende Zutaten einer hungernden Maschine. Liegt eine davon schon in der
--- Kiste neben der Maschine, ist nicht die Ware knapp, sondern der Greifarm.
local function note_missing(rec, e, recipe)
  local have = {}
  contents_into(have, e.get_inventory(defines.inventory.crafter_input))
  fluids_into(have, e)
  local sources = nil
  for _, ing in pairs(util.recipe_ingredients(recipe)) do
    local short = ing.amount - (have[ing.name] or 0)
    if short > 0 then
      bump(rec.miss, ing.name)
      if prototypes.item[ing.name] then
        sources = sources or feeders(e)
        for _, box in pairs(sources) do
          if box.valid and box.type ~= "transport-belt" and box.get_item_count(ing.name) >= short then
            bump(rec.near, ing.name)
            break
          end
        end
      end
    end
  end
end

--- Welches Produkt den Ausgang verstopft: das mit dem groessten Stapel
--- gemessen an der Rezeptmenge.
local function note_full(rec, e, products)
  local have = {}
  contents_into(have, e.get_output_inventory())
  fluids_into(have, e)
  local best, most = nil, 0
  for _, p in pairs(products) do
    local ratio = (have[p.name] or 0) / p.amount
    if ratio > most then best, most = p.name, ratio end
  end
  if best then bump(rec.full, best) end
end

local function recipe_name(e)
  local r = e.get_recipe()
  if r then return r.name end
  -- Oefen vergessen ihr Rezept im Leerlauf; Fassabfueller sind Oefen.
  if e.type ~= "furnace" then return nil end
  local prev = e.previous_recipe
  if not prev then return nil end
  local name = prev.name
  if type(name) == "string" then return name end
  return name and name.name
end

--- Labore: welche Pakete der laufenden Forschung fehlen.
local function note_lab(st, e, status)
  local l = st.labs
  if not l then
    l = { total = 0, working = 0, x = 0, y = 0, miss = {} }
    st.labs = l
    local current = e.force.current_research
    st.packs = {}
    for _, ing in pairs(current and current.research_unit_ingredients or {}) do
      st.packs[#st.packs + 1] = ing.name
    end
  end
  l.total = l.total + 1
  l.x, l.y = l.x + e.position.x, l.y + e.position.y
  if status == defines.entity_status.working then
    l.working = l.working + 1
    return
  end
  local have = {}
  contents_into(have, e.get_inventory(defines.inventory.lab_input))
  for _, pack in pairs(st.packs) do
    if (have[pack] or 0) <= 0 then bump(l.miss, pack) end
  end
end

function job.run(st, si, budget)
  if not st.sites then
    st.ti, st.slot = 1, 1
    st.sites = {}
    st.packs = {}
    st.labs = nil
  end

  local sites = st.sites
  local starving = util.starving_statuses()
  local full_output = defines.entity_status.full_output
  local disabled = defines.entity_status.disabled_by_control_behavior

  local spent, done = sweep.registry(st, si, TYPES, budget, function(e)
    local status = e.status or -1
    if e.type == "lab" then
      note_lab(st, e, status)
      return 2
    end

    local name, products
    local drill = e.type == "mining-drill"
    if drill then
      local target = e.mining_target
      if not (target and target.valid) then return end
      name = "mine:" .. target.name
      products = mined_from(target.name)
    else
      name = recipe_name(e)
      if not name then return end
      products = products_of(name)
    end

    local pos = e.position
    local key = name .. "|" .. math.floor(pos.x / CELL) .. "|" .. math.floor(pos.y / CELL)
    local rec = sites[key]
    if not rec then
      rec = { r = name, n = 0, x = 0, y = 0, done = 0, run = 0, speed = 0,
              st = {}, miss = {}, near = {}, full = {} }
      if drill then rec.out = #products > 0 and products or nil end
      sites[key] = rec
    end
    rec.n = rec.n + 1
    rec.x, rec.y = rec.x + pos.x, rec.y + pos.y
    bump(rec.st, util.status_name(status))

    if drill then
      -- Bohrer zaehlen ihre Zyklen nicht; "gelaufen" heisst hier: laeuft gerade
      -- oder steht nur, weil der Ausgang voll ist.
      if status ~= defines.entity_status.no_minable_resources then rec.run = rec.run + 1 end
      return
    end

    local finished = e.products_finished
    -- Der angefangene Zyklus zaehlt anteilig, sonst springt die Zahl bei
    -- Rezepten von mehreren Minuten und taugt erst nach langer Zeit.
    rec.done = rec.done + finished + (e.is_crafting() and e.crafting_progress or 0)
    if finished > 0 then rec.run = rec.run + 1 end
    if status ~= disabled then rec.speed = rec.speed + e.crafting_speed end

    if starving[status] then
      note_missing(rec, e, name)
      return 10
    elseif status == full_output and #products > 1 then
      note_full(rec, e, products)
      return 3
    end
  end)

  if not done then return spent, nil end

  local list = {}
  for _, rec in pairs(sites) do
    rec.x = math.floor(rec.x / rec.n)
    rec.y = math.floor(rec.y / rec.n)
    rec.miss = util.nil_if_empty(rec.miss)
    rec.near = util.nil_if_empty(rec.near)
    rec.full = util.nil_if_empty(rec.full)
    list[#list + 1] = rec
  end
  local labs = st.labs
  if labs then
    labs.x, labs.y = math.floor(labs.x / labs.total), math.floor(labs.y / labs.total)
    labs.miss = util.nil_if_empty(labs.miss)
  end

  local surface = game.surfaces[si]
  local payload = {
    surface = surface and surface.name or tostring(si),
    tick = game.tick,
    sites = #list > 0 and list or nil,
    labs = labs
  }
  st.sites, st.labs, st.packs = nil, nil, nil
  return spent, payload
end

return job

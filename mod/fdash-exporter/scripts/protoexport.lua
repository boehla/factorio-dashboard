-- Einmaliger Prototyp-Export nach script-output/fdash/prototypes.json.
--
-- Enthaelt Rezeptstruktur, Items, Ressourcen, Fluidnamen und Maschinen — alles,
-- was das Dashboard fuer Abhaengigkeitsgraph, Planer und Icon-Zuordnung braucht.
-- Laeuft nach jedem Mod-Wechsel neu, sonst nie.
--
-- Auch das ist gestueckelt: auf Pyanodons sind es ueber 10.000 Rezepte. Statt
-- eine riesige Tabelle aufzubauen und in einem Rutsch zu serialisieren, wird
-- blockweise serialisiert und an die Datei angehaengt.
--
-- Seit 0.6.0 steht auch alles darin, was ein Blueprint-Generator ueber Gebaeude
-- wissen muss: Grundflaeche, Energie, Fluidboxen mit Rohranschluessen, Logistik-
-- Teile, Module. Die Schluessel sind kurz und Standardwerte fehlen, weil das
-- hunderte Male vorkommt; was fehlt, steht jeweils am Eintrag. Wiederkehrende
-- Listen (Anschluss-, Modulkategorien) stehen einmal in `sets` und werden ueber
-- ihre Nummer benannt.
--
-- Hinweis: icon_stems bleibt leer. Die Runtime-API gibt keine Icon-Pfade heraus
-- ("LuaItemPrototype doesn't contain key icons"); die Zuordnung Prototyp -> PNG
-- kommt serverseitig aus data-raw-dump.json (factorio.exe --dump-data). Das
-- Feld bleibt aus Kompatibilitaet im Payload.

local util = require("scripts.util")
local publish = require("scripts.publish")

local protoexport = {}

local FILE = "fdash/prototypes.json"
local BLOCK = 400          -- Eintraege pro Serialisierungs-Block

--- Entity-Typen, die Rezepte ausfuehren (dieselben wie im assemblers-Job).
local CRAFTER_TYPES = { ["assembling-machine"] = true, ["furnace"] = true, ["rocket-silo"] = true }

--- Anteil der Crafts, bei denen ein Produkt ueberhaupt herauskommt.
---
--- 2.1 hat `probability` durch zwei Felder ersetzt: eine eigene
--- Wahrscheinlichkeit und einen Bereich auf einem Wurf, den sich mehrere
--- Produkte teilen (genau eines von ihnen kommt heraus). Zutaten haben keines
--- von beiden und landen bei 1.
local function probability_of(e)
  local prob = e.independent_probability or 1
  local shared = e.shared_probability
  if shared and shared.min and shared.max then prob = prob * (shared.max - shared.min) end
  return prob
end

-- Temperaturgrenzen ohne Grenze meldet die API als groesste float-Zahl.
local NO_LIMIT = 1e30

--- Temperaturgrenze, nil wenn sie nichts begrenzt.
local function limit(v)
  if type(v) ~= "number" or v > NO_LIMIT or v < -NO_LIMIT then return nil end
  return v
end

--- Zutaten/Produkte als kompakte {n=name, t=type, a=amount}-Liste.
--- amount ist der Erwartungswert pro Craft, damit sich /min exakt aus energy +
--- crafting_speed berechnen laesst: Mittel aus amount_min/amount_max, plus der
--- Bruchteil aus extra_count_fraction, mal Wahrscheinlichkeit. Die rohe
--- Wahrscheinlichkeit steht zusaetzlich in `p`: fuer eine Durchsatzrechnung ist
--- der Erwartungswert richtig, fuer die Frage "kommt das ueberhaupt sicher
--- heraus" nicht.
---
--- Nur wenn gesetzt: `ip` Menge, die Produktivitaet nicht vermehrt (Katalysator),
--- und bei Fluids `fi` Fluidbox-Nummer (1-basiert, Ein- und Ausgaenge getrennt
--- gezaehlt), `fo` weitere Fluidboxen fuer dasselbe Fluid, `t1`/`t2` erlaubte
--- Temperatur der Zutat, `tp` Temperatur des Produkts.
local function io_list(list)
  local r = {}
  for _, e in pairs(list or {}) do
    local amt = e.amount
    if not amt and e.amount_min and e.amount_max then amt = (e.amount_min + e.amount_max) / 2 end
    amt = (amt or 1) + (e.extra_count_fraction or 0)
    local prob = probability_of(e)
    local ignored = e.ignored_by_productivity
    local io = {
      n = e.name, t = e.type, a = amt * prob, p = (prob < 1) and prob or nil,
      ip = (ignored and ignored > 0) and ignored or nil
    }
    if e.type == "fluid" then
      local index = e.fluidbox_index
      io.fi = (index and index > 0) and index or nil
      io.fo = util.nil_if_empty(e.optional_fluidbox_indexes)
      if e.independent_probability then
        io.tp = e.temperature
      else
        io.t1 = limit(e.temperature or e.minimum_temperature)
        io.t2 = limit(e.temperature or e.maximum_temperature)
      end
    end
    r[#r + 1] = io
  end
  return r
end

-- ------------------------------------------------------- Gebaeude-Helfer
--
-- Zwischen den Factorio-Versionen wandern und verschwinden Prototyp-Felder, und
-- ein unbekannter Schluessel wirft. Alles ab hier liest deshalb ueber get/call:
-- ein fehlendes Feld kostet dann nur diesen einen Wert, nicht den Export.

--- Feld lesen, nil wenn es das Feld nicht gibt.
local function get(obj, key)
  if obj == nil then return nil end
  local ok, v = pcall(function() return obj[key] end)
  if ok then return v end
  return nil
end

--- Methode aufrufen, nil wenn es sie nicht gibt oder sie wirft.
local function call(obj, key, ...)
  if obj == nil then return nil end
  local ok, v = pcall(function(...) return obj[key](...) end, ...)
  if ok then return v end
  return nil
end

--- Rundet auf `digits` Nachkommastellen (Standard 0). Ganze Zahlen schreibt
--- table_to_json kurz, alles andere mit bis zu 50 Stellen.
local function round(v, digits)
  if type(v) ~= "number" then return nil end
  local f = 10 ^ (digits or 0)
  return math.floor(v * f + 0.5) / f
end

--- Zahl oder nil, wenn sie dem Standardwert entspricht.
local function unless(v, default)
  if v == default then return nil end
  return v
end

--- Vektor als {x, y}; die API liefert je nach Feld benannt oder nummeriert.
local function vec(v)
  if type(v) ~= "table" then return nil end
  local x, y = v.x or v[1], v.y or v[2]
  if type(x) ~= "number" or type(y) ~= "number" then return nil end
  return { round(x, 3), round(y, 3) }
end

--- Sortierte Schluessel einer Menge (nur die mit wahrem Wert).
local function key_list(set)
  local r = {}
  for k, v in pairs(set or {}) do if v then r[#r + 1] = k end end
  table.sort(r)
  return r
end

--- Nummer einer Liste in `sets[kind]`, neue Listen kommen dazu. Die erste
--- Liste einer Art ergibt nil: sie gilt ueberall, wo keine Nummer steht.
--- Liegt in storage, weil ein Speicherstand mitten im Export entstehen kann.
local function set_ref(state, kind, list)
  state.sets = state.sets or {}
  local known = state.sets[kind] or {}
  state.sets[kind] = known
  local text = table.concat(list, "\n")
  for i = 1, #known do
    if table.concat(known[i], "\n") == text then return (i > 1) and i or nil end
  end
  known[#known + 1] = list
  return (#known > 1) and #known or nil
end

--- Mitte des Tiles, in dem ein Anschluss liegt, relativ zur Gebaeudemitte.
--- Mods setzen Anschluesse gern knapp daneben (1.0390625 statt 1).
local function snap(v, size)
  if size % 2 == 1 then return math.floor(v + 0.5) end
  return math.floor(v) + 0.5
end

--- Fluidboxen in der Reihenfolge des Spiels, die der Energiequelle zuletzt.
---   k  "i" Eingang, "o" Ausgang, "io" beides; fehlt bei reinem Durchfluss
---      (Rohre, Tanks, Ventile)
---   e  gehoert zur Energiequelle
---   f  einziges erlaubtes Fluid, v Volumen, t1/t2 erlaubte Temperatur
---   cc Nummer in sets.fluid_cats (fehlt = 1)
---   c  Rohranschluesse fuer Richtung Nord: x/y ist das Randtile IM Gebaeude,
---      relativ zur Mitte, d die Richtung nach aussen (fehlt = 0 = Nord). Eine
---      Vierteldrehung im Uhrzeigersinn macht daraus (-y, x) und d + 4.
---      fl nur wenn die Flussrichtung von k abweicht, ug maximale Distanz eines
---      unterirdischen Anschlusses, l verbindet nur per Skript.
local KIND = { ["input"] = "i", ["output"] = "o", ["input-output"] = "io" }

local function fluid_boxes(state, proto)
  local boxes = get(proto, "fluidbox_prototypes")
  if not boxes or #boxes == 0 then return nil end

  -- Die Fluidboxen der Energiequelle haengt das Spiel hinten an und zaehlt sie
  -- fuer sich, erkennbar sind sie nur ueber die Energiequelle selbst.
  local source = get(proto, "fluid_energy_source_prototype")
  local main = #boxes
  if source then main = main - (get(source, "output_fluid_box") and 2 or 1) end

  local w, h = proto.tile_width, proto.tile_height
  local r = {}
  for i = 1, #boxes do
    local box = boxes[i]
    local kind = KIND[get(box, "production_type")]
    local cats, conns = {}, {}
    for _, c in pairs(get(box, "pipe_connections") or {}) do
      for _, cat in pairs(get(c, "connection_category") or {}) do cats[cat] = true end
      local pos = c.positions[1]
      local flow = KIND[c.flow_direction]
      conns[#conns + 1] = {
        x = snap(pos.x, w), y = snap(pos.y, h),
        d = unless(c.direction, 0),
        fl = unless(flow, kind or "io"),
        ug = (c.connection_type == "underground") and (c.max_underground_distance or 0) or nil,
        l = (c.connection_type == "linked") and true or nil
      }
    end
    local filter = get(box, "filter")
    local energy = i > main
    r[i] = {
      k = kind, e = energy or nil,
      f = filter and filter.name or nil,
      v = call(box, "get_volume"),
      t1 = (energy and i == main + 1) and limit(get(source, "minimum_input_temperature")) or nil,
      t2 = (energy and i == main + 1) and limit(get(source, "maximum_input_temperature")) or nil,
      cc = set_ref(state, "fluid_cats", key_list(cats)),
      c = util.nil_if_empty(conns)
    }
  end
  return r
end

--- Energiequelle in den Eintrag `r` schreiben. Strom ist der Normalfall und
--- steht nicht da.
---   en   "burner", "fluid", "heat" oder "void" (braucht nichts)
---   eu   Verbrauch in W bei Volllast, dr Grundlast in W, wenn sie nicht das
---        uebliche Dreissigstel ist
---   fc   Brennstoffkategorien (burner), ef Wirkungsgrad, wenn nicht 1
---   burn Fluid wird verbrannt statt nur Waerme abzugeben, fu Verbrauch in
---        Einheiten/s, soweit fest
---   heat Waermeanschluesse und Mindesttemperatur
local function energy_into(r, proto)
  local eu = round((call(proto, "get_max_energy_usage") or 0) * 60)
  r.eu = unless(eu, 0)

  local burner = get(proto, "burner_prototype")
  local fluid = get(proto, "fluid_energy_source_prototype")
  local heat = get(proto, "heat_energy_source_prototype")
  local electric = get(proto, "electric_energy_source_prototype")
  if burner then
    r.en = "burner"
    r.fc = util.nil_if_empty(key_list(get(burner, "fuel_categories")))
    r.ef = unless(get(burner, "effectivity"), 1)
  elseif fluid then
    r.en = "fluid"
    r.burn = get(fluid, "burns_fluid") or nil
    -- Mit scale_fluid_usage richtet sich ein Verbrenner nach dem Brennwert, die Zahl ist dann nur sein Hoechstwert.
    if not (r.burn and get(fluid, "scale_fluid_usage")) then
      r.fu = unless(round((get(fluid, "fluid_usage_per_tick") or 0) * 60, 3), 0)
    end
    r.ef = unless(get(fluid, "effectivity"), 1)
  elseif heat then
    r.en = "heat"
    local conns = {}
    for _, c in pairs(get(heat, "connections") or {}) do
      local pos = vec(c.position)
      if pos then
        conns[#conns + 1] = {
          x = snap(pos[1], proto.tile_width), y = snap(pos[2], proto.tile_height), d = unless(c.direction, 0)
        }
      end
    end
    r.heat = { t = get(heat, "min_working_temperature"), c = util.nil_if_empty(conns) }
  elseif electric then
    local drain = round((get(electric, "drain") or 0) * 60)
    if eu and math.abs(drain - eu / 30) > 1 then r.dr = drain end
  elseif get(proto, "void_energy_source_prototype") then
    r.en = "void"
    r.eu = nil
  end
end

--- Worauf ein Gebaeude steht: "water" nur auf Wasser, "any" ueberall, nil an
--- Land. tile_buildability_rules sind Zusatzregeln (Uferpumpe); davon wird nur
--- gemeldet, dass es sie gibt.
local function ground_of(proto)
  local layers = get(get(proto, "collision_mask"), "layers")
  if not layers then return nil end
  if #(get(proto, "tile_buildability_rules") or {}) > 0 then return "rules" end
  if layers.ground_tile then return "water" end
  if not layers.water_tile then return "any" end
  return nil
end

--- Item, das die Entity setzt.
local function item_of(proto)
  local place = get(proto, "items_to_place_this")
  return place and place[1] and place[1].name or nil
end

--- Grundflaeche fuer Richtung Nord; h fehlt bei quadratischen Gebaeuden.
local function size_into(r, proto)
  r.w = proto.tile_width
  r.h = unless(proto.tile_height, proto.tile_width)
end

--- Tempo eines Belts, Splitters oder Loaders in Items/s auf beiden Spuren
--- zusammen: 8 Items je Tile, 60 Ticks.
local function belt_rate(proto)
  local speed = get(proto, "belt_speed")
  return speed and round(speed * 480, 3) or nil
end

-- Splitter kennt der Belt-Prototyp nicht. Gleiches Tempo und baubar genuegt:
-- je Belt-Stufe gibt es einen.
local splitter_by_rate = nil
local function splitter_for(rate)
  if not splitter_by_rate then
    splitter_by_rate = {}
    local names = {}
    for name, proto in pairs(prototypes.entity) do
      if proto.type == "splitter" and not proto.hidden and item_of(proto) then names[#names + 1] = name end
    end
    table.sort(names)
    for _, name in pairs(names) do
      local v = belt_rate(prototypes.entity[name])
      if v and not splitter_by_rate[v] then splitter_by_rate[v] = name end
    end
  end
  return rate and splitter_by_rate[rate] or nil
end

--- Logistik-Teile je Entity-Typ: was ausser Groesse und Item noch zaehlt.
local LOGISTICS = {
  -- rs/es Dreh- und Ausfahrtempo je Tick (Umdrehungen bzw. Tiles), pick/drop
  -- relativ zur Mitte fuer Richtung Nord, sb Bonus auf die Handgroesse, bs
  -- Stapelhoehe auf dem Belt, flt Filterplaetze
  ["inserter"] = function(r, proto)
    r.rs = round(call(proto, "get_inserter_rotation_speed"), 5)
    r.es = round(call(proto, "get_inserter_extension_speed"), 5)
    r.pick = vec(get(proto, "inserter_pickup_position"))
    r.drop = vec(get(proto, "inserter_drop_position"))
    r.flt = unless(get(proto, "filter_count"), 0)
    r.bulk = get(proto, "bulk") or nil
    r.sb = unless(get(proto, "inserter_stack_size_bonus"), 0)
    r.bs = unless(get(proto, "inserter_max_belt_stack_size"), 1)
    energy_into(r, proto)
  end,
  -- v Items/s beider Spuren, ug/sp zugehoeriger Untergrund und Splitter
  ["transport-belt"] = function(r, proto)
    local ug = get(proto, "related_underground_belt")
    r.v = belt_rate(proto)
    r.ug = ug and ug.name or nil
    r.sp = splitter_for(r.v)
  end,
  -- max: groesster Abstand der beiden Enden (max - 1 Tiles dazwischen)
  ["underground-belt"] = function(r, proto)
    r.v = belt_rate(proto)
    r.max = get(proto, "max_underground_distance")
  end,
  ["splitter"] = function(r, proto) r.v = belt_rate(proto) end,
  ["loader"] = function(r, proto) r.v = belt_rate(proto) end,
  ["loader-1x1"] = function(r, proto) r.v = belt_rate(proto) end,
  -- cap Inhalt; die Distanz eines Untergrundrohrs steht am Anschluss (ug)
  ["pipe"] = function(r, proto) r.cap = get(proto, "fluid_capacity") end,
  ["pipe-to-ground"] = function(r, proto) r.cap = get(proto, "fluid_capacity") end,
  ["storage-tank"] = function(r, proto) r.cap = get(proto, "fluid_capacity") end,
  -- fps Durchsatz in Einheiten/s
  ["pump"] = function(r, proto)
    r.fps = round((call(proto, "get_pumping_speed") or 0) * 60)
    energy_into(r, proto)
  end,
  ["offshore-pump"] = function(r, proto)
    r.fps = round((call(proto, "get_pumping_speed") or 0) * 60)
    energy_into(r, proto)
  end,
  -- mode "overflow" oeffnet ueber, "top-up" unter der Schwelle thr (Anteil)
  ["valve"] = function(r, proto)
    r.fps = round((call(proto, "get_valve_flow_rate") or 0) * 60)
    r.mode = get(proto, "valve_mode")
    r.thr = unless(round(get(proto, "valve_threshold"), 3), 0)
  end,
  -- area Versorgungsradius ab Mitte, wire Leitungslaenge
  ["electric-pole"] = function(r, proto)
    r.area = call(proto, "get_supply_area_distance")
    r.wire = call(proto, "get_max_wire_distance")
  end,
  -- slots Plaetze, mode Logistikart
  ["container"] = function(r, proto)
    r.slots = call(proto, "get_inventory_size", defines.inventory.chest)
  end,
  ["logistic-container"] = function(r, proto)
    r.slots = call(proto, "get_inventory_size", defines.inventory.chest)
    r.mode = get(proto, "logistic_mode")
  end,
  -- fc Brennstoffkategorien, slots Brennstoffplaetze
  ["locomotive"] = function(r, proto)
    r.slots = get(get(proto, "burner_prototype"), "fuel_inventory_size")
    energy_into(r, proto)
  end
}

--- Serialisiert eine Block-Tabelle und schneidet die aeusseren Klammern ab,
--- damit sich die Bloecke zu einem Objekt zusammensetzen lassen.
local function block_body(tbl)
  if not next(tbl) then return "" end
  local json = helpers.table_to_json(tbl)
  return string.sub(json, 2, #json - 1)
end

local function append(text)
  publish.write(FILE, text, true)
end

-- Phasen in fester Reihenfolge. `names` liefert die sortierte Namensliste,
-- `entry` den Wert zum Namen (zweites Argument: Exportstand fuer set_ref).
-- `cost` gewichtet teure Eintraege im Budget: ein Gebaeude mit zehn Fluidboxen
-- liest ein Vielfaches dessen, was ein Rezept braucht.
local PHASES = {
  {
    key = "recipes",
    names = function()
      local n = {}
      for name, _ in pairs(prototypes.recipe) do n[#n + 1] = name end
      table.sort(n)
      return n
    end,
    entry = function(name)
      local proto = prototypes.recipe[name]
      if not proto then return nil end
      -- Die Runtime-API kennt nur LuaRecipePrototype.energy; energy_required
      -- ist der Data-Stage-Name und wirft hier. Frueher fiel deshalb JEDES
      -- Rezept still auf 0.5 s zurueck.
      local ok, energy = pcall(function() return proto.energy end)
      if not ok or type(energy) ~= "number" or energy <= 0 then
        ok, energy = pcall(function() return proto.energy_required end)
      end
      -- allow_productivity entscheidet, ob sich ein Schritt ueber Module
      -- ueberhaupt beschleunigen laesst — bei Pyanodons die erste Frage, wenn
      -- eine Stufe zu langsam ist.
      local okp, prod_allowed = pcall(function() return proto.allow_productivity end)
      return {
        order = proto.order,
        -- 2.1: ein Rezept hat eine Liste von Kategorien statt einer; das
        -- Dashboard erwartet einen String, die erste ist die Hauptkategorie.
        category = proto.categories and proto.categories[1] or nil,
        -- Vollstaendig nur, wenn es mehrere sind: fuer die Frage, welches
        -- Gebaeude das Rezept kann, zaehlt jede davon.
        cats = (proto.categories and #proto.categories > 1) and proto.categories or nil,
        main = proto.main_product and proto.main_product.name or nil,
        hid = proto.hidden or nil,
        e = (ok and type(energy) == "number" and energy > 0) and energy or 0.5,
        prodmod = (okp and prod_allowed) and true or nil,
        -- Nur diese Modularten nimmt eine Maschine mit diesem Rezept an, z. B. bei der Aufzucht das Tier selbst
        modcat = get(proto, "allowed_module_categories") and key_list(proto.allowed_module_categories) or nil,
        ing = io_list(proto.ingredients),
        prod = io_list(proto.products)
      }
    end
  },
  {
    key = "technologies",
    names = function()
      local n = {}
      for name, _ in pairs(prototypes.technology) do n[#n + 1] = name end
      table.sort(n)
      return n
    end,
    -- Was eine Technologie kostet und was sie freischaltet. Der Laufzeit-Job
    -- research_state meldet nur, was gerade forschbar ist; ob sich das lohnt,
    -- steht hier. Prototypdaten, also einmalig und zur Laufzeit gratis.
    entry = function(name)
      local proto = prototypes.technology[name]
      if not proto then return nil end

      local pre = {}
      for pname, _ in pairs(proto.prerequisites or {}) do pre[#pre + 1] = pname end
      table.sort(pre)

      local unlocks = {}
      for _, effect in pairs(proto.effects or {}) do
        if effect.type == "unlock-recipe" and effect.recipe then
          unlocks[#unlocks + 1] = effect.recipe
        end
      end

      local packs = {}
      local unit = proto.research_unit_ingredients
      for _, ing in pairs(unit or {}) do
        packs[#packs + 1] = { n = ing.name, a = ing.amount }
      end

      return {
        order = proto.order,
        pre = (#pre > 0) and pre or nil,
        unlocks = (#unlocks > 0) and unlocks or nil,
        count = proto.research_unit_count,
        e = proto.research_unit_energy,
        packs = (#packs > 0) and packs or nil,
        max_level = proto.max_level,
        upgrade = proto.upgrade or nil
      }
    end
  },
  {
    key = "items",
    names = function()
      local n = {}
      for name, _ in pairs(prototypes.item) do n[#n + 1] = name end
      table.sort(n)
      return n
    end,
    entry = function(name)
      local proto = prototypes.item[name]
      if not proto then return nil end
      -- Manche Items entstehen in keinem Rezept, sondern beim Verbrennen
      -- (leere Brennstoffzellen). Ohne diesen Hinweis sieht das wie ein
      -- unherstellbares Item aus.
      local burnt = proto.burnt_result
      -- st Stapelgroesse, fuel Brennwert in J, fc Brennstoffkategorien
      local fuel = unless(round(get(proto, "fuel_value")), 0)
      return {
        order = proto.order,
        group = proto.group and proto.group.name or nil,
        burnt = burnt and burnt.name or nil,
        st = get(proto, "stack_size"),
        fuel = fuel,
        fc = fuel and util.nil_if_empty(get(proto, "fuel_categories")) or nil
      }
    end
  },
  {
    key = "resources",
    names = function()
      local n = {}
      for name, proto in pairs(prototypes.entity) do
        if proto.type == "resource" then n[#n + 1] = name end
      end
      table.sort(n)
      return n
    end,
    entry = function(name)
      local info = util.resource_info(name)
      if not info then return nil end
      return {
        infinite = info.infinite,
        mining_time = info.mining_time,
        normal = (info.normal > 0) and info.normal or nil,
        product = info.product
      }
    end
  },
  {
    key = "fluid_names",
    names = function()
      local n = {}
      for name, _ in pairs(prototypes.fluid) do n[#n + 1] = name end
      table.sort(n)
      return n
    end,
    entry = function(_name) return true end
  },
  {
    -- Gebaeude, die Rezepte ausfuehren. Gebraucht fuer "wie viele Maschinen
    -- sind das": gemessen ist das Tempo nur fuer Items, die schon laufen.
    key = "crafters",
    cost = 10,
    names = function()
      local n = {}
      for name, proto in pairs(prototypes.entity) do
        if CRAFTER_TYPES[proto.type] then n[#n + 1] = name end
      end
      table.sort(n)
      return n
    end,
    entry = function(name, state)
      local proto = prototypes.entity[name]
      if not proto then return nil end
      local cats = {}
      for cat, _ in pairs(proto.crafting_categories or {}) do cats[#cats + 1] = cat end
      table.sort(cats)
      if #cats == 0 then return nil end
      local ok, speed = pcall(function() return proto.get_crafting_speed() end)
      local r = {
        cats = cats,
        speed = (ok and type(speed) == "number") and speed or 1,
        modules = proto.module_inventory_size,
        item = item_of(proto),
        -- Ofen und Silo: ein Ofen laesst sich kein Rezept vorgeben
        typ = unless(proto.type, "assembling-machine"),
        hid = proto.hidden or nil,
        norot = (get(proto, "supports_direction") == false) and true or nil,
        nomir = (get(proto, "allows_flipping") == false) and true or nil,
        ground = ground_of(proto),
        -- Wirft das Erzeugnis selbst aus (auf Belt oder Boden), Punkt fuer Nord
        out = vec(get(proto, "vector_to_place_result")),
        -- Ohne Rezept sind alle Fluidboxen da und verbinden sich mit Rohren
        -- daneben; mit Rezept nur die, die es belegt.
        fbon = (get(proto, "fluid_boxes_off_when_no_fluid_recipe") == false) and true or nil,
        fb = fluid_boxes(state, proto)
      }
      size_into(r, proto)
      energy_into(r, proto)

      local fixed = get(proto, "fixed_recipe")
      r.fixed = fixed and (type(fixed) == "string" and fixed or fixed.name) or nil
      -- Mehr Zutaten bzw. Produkte nimmt das Gebaeude nicht an
      local max_in, max_out = get(proto, "ingredient_count"), get(proto, "max_item_product_count")
      r.maxin = (max_in and max_in < 255) and max_in or nil
      r.maxout = (max_out and max_out < 255) and max_out or nil

      -- Eingebaute Wirkung in Prozent, zaehlt wie ein Modul: -100 Tempo heisst,
      -- dass das Gebaeude ohne Module (fast) steht.
      local base = get(get(proto, "effect_receiver"), "base_effect")
      r.bs = unless(round((get(base, "speed") or 0) * 100, 3), 0)
      r.bp = unless(round((get(base, "productivity") or 0) * 100, 3), 0)

      if (r.modules or 0) > 0 then
        r.eff = set_ref(state, "effects", key_list(get(proto, "allowed_effects")))
        local allowed = get(proto, "allowed_module_categories")
        -- 0: keine Einschraenkung
        if allowed then r.mcat = set_ref(state, "module_cats", key_list(allowed)) else r.mcat = 0 end
      end

      local surf = {}
      for _, c in pairs(get(proto, "surface_conditions") or {}) do
        surf[#surf + 1] = { p = c.property, min = limit(c.min), max = limit(c.max) }
      end
      r.surf = util.nil_if_empty(surf)
      return r
    end
  },
  {
    -- Alles, was ein Block ausser den Maschinen braucht. Nur, was ein Item
    -- setzt; die Felder je Typ stehen bei LOGISTICS.
    key = "logistics",
    cost = 5,
    names = function()
      local n = {}
      for name, proto in pairs(prototypes.entity) do
        if LOGISTICS[proto.type] and item_of(proto) then n[#n + 1] = name end
      end
      table.sort(n)
      return n
    end,
    entry = function(name, state)
      local proto = prototypes.entity[name]
      if not proto then return nil end
      local r = { t = proto.type, item = item_of(proto), hid = proto.hidden or nil }
      size_into(r, proto)
      r.fb = fluid_boxes(state, proto)
      LOGISTICS[proto.type](r, proto)
      return r
    end
  },
  {
    -- Module sind Items; eff in Prozent, damit die Zahlen kurz bleiben.
    key = "modules",
    names = function()
      local n = {}
      for name, proto in pairs(prototypes.item) do
        if proto.type == "module" then n[#n + 1] = name end
      end
      table.sort(n)
      return n
    end,
    entry = function(name)
      local proto = prototypes.item[name]
      if not proto then return nil end
      local eff = {}
      for effect, v in pairs(call(proto, "get_module_effects") or get(proto, "module_effects") or {}) do
        eff[effect] = unless(round(v * 100, 2), 0)
      end
      return { cat = get(proto, "category"), tier = get(proto, "tier"), eff = util.nil_if_empty(eff) }
    end
  },
  {
    -- Fluids mit Brennwert (J je Einheit) oder einer anderen Temperatur als 15.
    key = "fluids",
    names = function()
      local n = {}
      for name, _ in pairs(prototypes.fluid) do n[#n + 1] = name end
      table.sort(n)
      return n
    end,
    entry = function(name)
      local proto = prototypes.fluid[name]
      if not proto then return nil end
      return util.nil_if_empty({
        fuel = unless(round(get(proto, "fuel_value")), 0),
        temp = unless(limit(get(proto, "default_temperature")), 15)
      })
    end
  },
  {
    -- Muss als letzte Phase laufen: die Nummern vergeben die anderen.
    key = "sets",
    names = function() return { "effects", "fluid_cats", "module_cats" } end,
    entry = function(name, state) return state.sets and state.sets[name] or nil end
  },
}

function protoexport.start()
  storage.protoexport = { phase = 0, i = 0, names = nil, first = true, done = false }
end

function protoexport.running()
  local s = storage.protoexport
  return s ~= nil and not s.done
end

--- Verarbeitet bis zu `budget` Prototypen. Rueckgabe: verbrauchtes Budget.
function protoexport.step(budget)
  local s = storage.protoexport
  if not s or s.done then return 0 end

  -- Start: Datei anlegen und oeffnendes Objekt schreiben
  if s.phase == 0 then
    publish.write(FILE, "{", false)
    s.phase = 1
    s.i = 0
    s.names = nil
    s.first = true
    append(publish.jstr(PHASES[1].key) .. ":{")
    return 1
  end

  local phase = PHASES[s.phase]
  if not phase then
    -- entities/icon_stems bleiben absichtlich leer (siehe Kopfkommentar)
    append('},"entities":{},"icon_stems":{}}')
    s.done = true
    s.names = nil
    s.sets = nil
    log("[fdash-exporter] prototype export written to script-output/" .. FILE)
    return 1
  end

  if not s.names then
    s.names = phase.names()
    s.i = 0
  end

  local names = s.names
  local total = #names
  local block = {}
  local count = 0

  while count < budget and count < BLOCK and s.i < total do
    s.i = s.i + 1
    local name = names[s.i]
    local value = phase.entry(name, s)
    if value ~= nil then block[name] = value end
    count = count + (phase.cost or 1)
  end

  if next(block) then
    local body = block_body(block)
    if body ~= "" then
      append((s.first and "" or ",") .. body)
      s.first = false
    end
  end

  if s.i >= total then
    -- Phase fertig: naechstes Objekt oeffnen
    s.phase = s.phase + 1
    s.names = nil
    s.first = true
    local nxt = PHASES[s.phase]
    if nxt then
      append("}," .. publish.jstr(nxt.key) .. ":{")
    end
  end

  return math.max(1, count)
end

return protoexport

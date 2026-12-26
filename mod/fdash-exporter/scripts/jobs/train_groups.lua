-- Zuggruppen: welcher Fahrplan gilt fuer welche Ware.
--
-- Der Zug-Job meldet nur Problemzuege. Wer eine neue Station plant, braucht
-- aber den Normalfall: welchen Stationsnamen faehrt die Gruppe wirklich an?
-- Ein Blueprint mit einem selbst ausgedachten Namen sieht fertig aus und wird
-- trotzdem nie angefahren.
--
-- Alle Zuege einer Gruppe teilen sich Fahrplan und Interrupts. Der teure
-- Inhalt wird deshalb nur beim ersten Zug einer Gruppe gelesen, die uebrigen
-- werden nur gezaehlt. Zuege ohne Gruppe kommen hier nicht vor.

local sweep = require("scripts.sweep")

local job = { name = "train_groups", per_surface = false, interval = 18000 }

-- Zu Beginn ist fast jeder Zug der erste seiner Gruppe. Ohne eigene Grenze
-- laegen im ersten Tick hunderte Fahrplaene statt hunderter Zaehler.
local MAX_PER_TICK = 20

--- Fahrplaneintrag ohne das, was nicht serialisierbar ist (rail ist eine
--- Entity). Leere Listen weglassen: sie kaemen als {} statt [] an.
local function copy_records(records)
  local out = {}
  for _, r in pairs(records or {}) do
    if r.station and not r.temporary then
      out[#out + 1] = {
        station = r.station,
        wait_conditions = (r.wait_conditions and next(r.wait_conditions)) and r.wait_conditions or nil
      }
    end
  end
  return #out > 0 and out or nil
end

local function copy_interrupts(interrupts)
  local out = {}
  for _, i in pairs(interrupts or {}) do
    out[#out + 1] = {
      name = i.name,
      conditions = (i.conditions and next(i.conditions)) and i.conditions or nil,
      targets = copy_records(i.targets),
      inside_interrupt = i.inside_interrupt or nil
    }
  end
  return #out > 0 and out or nil
end

--- Womit die Lok gerade faehrt. nil bei leerem Tank oder E-Lok.
local function fuel_of(loco)
  local inv = loco.get_fuel_inventory()
  if not inv then return nil end
  for i = 1, #inv do
    if inv[i].valid_for_read then return inv[i].name end
  end
  return nil
end

function job.run(st, _si, budget)
  if not st.trains then
    st.trains = game.train_manager.get_trains{}
    st.i = 0
    st.groups = {}
    -- Fast alle Gruppen haben dieselben Interrupts; jeder Satz steht nur einmal da.
    st.sets, st.set_index = {}, {}
  end
  st.extra = 0

  local spent, done = sweep.array(st, st.trains, math.min(budget, MAX_PER_TICK), function(tr)
    if not (tr and tr.valid) then return end
    local group = tr.group
    if not group or group == "" then return end

    local g = st.groups[group]
    if not g then
      st.extra = st.extra + 8
      local schedule = tr.get_schedule()
      g = { trains = 0, cars = {}, records = copy_records(schedule.get_records()) }
      for _, c in pairs(tr.carriages) do g.cars[#g.cars + 1] = c.name end

      local interrupts = copy_interrupts(schedule.get_interrupts())
      if interrupts then
        local key = helpers.table_to_json(interrupts)
        if not st.set_index[key] then
          st.sets[#st.sets + 1] = interrupts
          st.set_index[key] = #st.sets
        end
        g.interrupts = st.set_index[key]
      end
      st.groups[group] = g
    end

    g.trains = g.trains + 1
    -- Der erste Zug kann gerade leer sein, dann verraet es ein anderer.
    if not g.fuel then
      local loco = tr.locomotives.front_movers[1] or tr.locomotives.back_movers[1]
      if loco and loco.valid then
        st.extra = st.extra + 1
        g.fuel = fuel_of(loco)
      end
    end
  end)

  local cost = spent + st.extra
  if not done then return cost, nil end

  local payload = {
    groups = st.groups,
    interrupt_sets = #st.sets > 0 and st.sets or nil
  }
  st.trains, st.groups, st.sets, st.set_index = nil, nil, nil, nil
  return cost, payload
end

return job

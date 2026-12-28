-- Zuege: nur Problemzuege uebertragen, der Rest als Zaehler.
--
-- Global (nicht pro Surface), weil der Train-Manager alle Oberflaechen kennt.
-- Die Zugliste wird zum Pass-Start eingefroren und danach budgetiert
-- abgearbeitet; LuaTrain-Referenzen sind speicherbar, ungueltige werden beim
-- Durchlauf uebersprungen.

local sweep = require("scripts.sweep")
local util = require("scripts.util")

local job = { name = "trains", per_surface = false, interval = 300 }

-- Robust gegen fehlende defines: Vergleich ueber die Status-NAMEN, nicht ueber
-- defines.train_state.X als Tabellen-Key (kann in manchen Versionen nil sein).
local PROBLEM_STATES = {
  no_path = true, path_lost = true, no_schedule = true,
  destination_full = true, manual_control = true, manual_control_stop = true
}

--- Ein Multidrop-Zug steht an seiner Station und faehrt erst los, wenn die
--- gewuenschte Ware irgendwo bereitliegt. Er ist im Zustand wait_station, nicht
--- destination_full; die Ware steht nur als Signal an der Station.
local function multidrop_wants(tr, stop)
  local is_multidrop = false
  for _, i in pairs(tr.get_schedule().get_interrupts() or {}) do
    if i.name and string.find(string.lower(i.name), "multidrop", 1, true) then is_multidrop = true end
  end
  if not is_multidrop then return nil end
  local signals = stop.get_signals(defines.wire_connector_id.circuit_red,
                                   defines.wire_connector_id.circuit_green)
  local wants = {}
  for _, s in pairs(signals or {}) do
    local kind = s.signal.type or "item"
    if s.count > 0 and (kind == "item" or kind == "fluid") then
      wants[#wants + 1] = { type = kind, name = s.signal.name }
    end
  end
  return #wants > 0 and wants or nil
end

--- Zuege im Bahnhof: leere Multidrop-Zuege mit offenem Wunsch und Zuege, die
--- auf "voll" warten, aber zwei Waren geladen haben (die werden nie voll).
local function check_parked(st, tr)
  local stop = tr.station
  if not (stop and stop.valid) then return end
  st.extra = st.extra + 1
  local contents, fluids = tr.get_contents(), tr.get_fluid_contents()
  local schedule = tr.get_schedule()
  local pos = stop.position
  local entry = {
    id = tr.id, at = stop.backer_name, surface = stop.surface.name,
    x = math.floor(pos.x), y = math.floor(pos.y),
    ticks = game.tick - (schedule.tick_of_last_activity or game.tick)
  }

  if not next(contents) and not next(fluids) then
    st.extra = st.extra + 2
    entry.wants = multidrop_wants(tr, stop)
    if entry.wants then st.waiting[#st.waiting + 1] = entry end
  elseif #contents > 1 then
    local record = schedule.get_record{ schedule_index = schedule.current }
    for _, w in pairs(record and record.wait_conditions or {}) do
      if w.type == "full" then
        entry.cargo = {}
        for _, c in pairs(contents) do entry.cargo[#entry.cargo + 1] = { name = c.name, count = c.count } end
        st.mixed[#st.mixed + 1] = entry
        return
      end
    end
  end
end

function job.run(st, _si, budget)
  if not st.trains or not st.waiting then
    st.trains = game.train_manager.get_trains{}
    st.i = 0
    st.problems = {}
    st.waiting = {}
    st.mixed = {}
    st.total = 0
    st.ok = 0
  end
  st.extra = 0

  local problems = st.problems

  local spent, done = sweep.array(st, st.trains, budget, function(tr)
    if not (tr and tr.valid) then return end
    st.total = st.total + 1

    local sname = util.train_state_name(tr.state)
    if not PROBLEM_STATES[sname] then
      st.ok = st.ok + 1
      if sname == "wait_station" then check_parked(st, tr) end
      return
    end

    -- Nur fuer Problemzuege lohnt der teure Inhalts-Read.
    st.extra = st.extra + 4

    local station = nil
    local sched = tr.schedule
    if sched and sched.records and sched.current and sched.records[sched.current] then
      station = sched.records[sched.current].station
    end

    -- Ladung: was steckt fest? Nur die groessten Posten, damit die Payload
    -- klein bleibt.
    local cargo = {}
    local okc, contents = pcall(function() return tr.get_contents() end)
    if okc and contents then
      for _, c in pairs(contents) do
        cargo[#cargo + 1] = { name = c.name, count = c.count }
      end
    end
    local okf, fluids = pcall(function() return tr.get_fluid_contents() end)
    if okf and fluids then
      for fname, amount in pairs(fluids) do
        cargo[#cargo + 1] = { name = fname, count = math.floor(amount) }
      end
    end
    table.sort(cargo, function(a, b) return a.count > b.count end)
    local top = {}
    for i = 1, math.min(3, #cargo) do top[i] = cargo[i] end

    local loco = tr.front_stock
    problems[#problems + 1] = {
      id = tr.id,
      surface = (loco and loco.valid) and loco.surface.name or nil,
      state = sname,
      schedule_station = station,
      -- Eine leere Lua-Tabelle serialisiert als {} statt []. Der Consumer
      -- erwartet hier eine Liste, deshalb den Schluessel lieber ganz weglassen.
      cargo = #top > 0 and top or nil
    }

    -- Leer und das Ziel nimmt niemanden auf: der Zug will laden und findet
    -- keine freie Beladestation. Ob das Ziel eine ist, liest der Server aus
    -- dem Namen. Die Dauer kommt aus dem Spiel, sie stimmt also auch nach
    -- einem Neustart des Dashboards.
    if sname == "destination_full" and #cargo == 0 and station then
      local stop = tr.station
      local pos = (stop and stop.valid and stop.position)
        or (loco and loco.valid and loco.position) or { x = 0, y = 0 }
      st.waiting[#st.waiting + 1] = {
        id = tr.id, station = station,
        surface = (loco and loco.valid) and loco.surface.name or nil,
        at = (stop and stop.valid) and stop.backer_name or nil,
        x = math.floor(pos.x), y = math.floor(pos.y),
        ticks = game.tick - (tr.get_schedule().tick_of_last_activity or game.tick)
      }
    end
  end)

  local cost = spent + st.extra
  if not done then return cost, nil end

  local total, ok = st.total, st.ok
  local waiting, mixed = st.waiting or {}, st.mixed or {}
  st.trains, st.problems, st.waiting, st.mixed = nil, nil, nil, nil
  return cost, {
    problems = problems,
    waiting = waiting,
    mixed = #mixed > 0 and mixed or nil,
    totals = { total = total, ok = ok, problem = total - ok }
  }
end

return job

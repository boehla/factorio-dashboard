-- Testfeld fuer einen Block aus dem Planner.
--
-- Laeuft als Szenario in einer eigenen Factorio-Instanz (factorio --test-scenario), die der
-- BlockTestService startet und danach wieder wegraeumt. Baut den Blueprint in einen Gleisring, stellt an
-- jede Station einen Waggon, fuellt die Zutaten nach, leert die Produkte und misst, was die Maschinen
-- schaffen. Zuege fahren hier keine, und Strom gibt es unbegrenzt.
--
-- Daneben liegen job.lua (Auftrag aus BlockTestJob) und ring.lua (test-ring.json).
-- Heraus kommt script-output/progress.json, zuletzt result.json; beide haben denselben Aufbau.

local job = helpers.json_to_table(require("job"))
local ring_parts = helpers.json_to_table(require("ring"))

local SURFACE = "fdash-block-test"
local CELL = 128
local STEP = 30 -- so oft wird nachgefuellt und nachgesehen, in Ticks
local MARGIN = 16 -- so weit darf ein Blueprint ueber seine Zellen hinausragen
local INV = defines.inventory

local ROLLING = { locomotive = true, ["cargo-wagon"] = true, ["fluid-wagon"] = true, ["artillery-wagon"] = true }
local CRAFTING = { ["assembling-machine"] = true, furnace = true, ["rocket-silo"] = true }
local BELTS = { ["transport-belt"] = true, ["underground-belt"] = true, splitter = true }
local STATUS = {}
for name, id in pairs(defines.entity_status) do STATUS[id] = name end

local width, height = job.cellsWide * CELL, job.cellsHigh * CELL
local phase = "build" -- build, warmup, measure, done
local phase_start, steady_since = 0, nil
local problems = {}
local surface, force
local ring_units = {} -- was zum Gleisring gehoert und nicht zum Block
local ring_pole
local machines, stations, belts, chests, inserters, piped = {}, {}, {}, {}, {}, {}
local open_pipes = {} -- Fluide, die der Block an einem offenen Rohr erwartet
local stock_before = {}

local function problem(code, name, entity, detail)
  local position = entity and entity.position
  problems[#problems + 1] = {
    code = code, name = name, detail = detail,
    x = position and position.x, y = position and position.y
  }
end

local function is_rail(type)
  return type:find("rail", 1, true) ~= nil and not type:find("signal", 1, true)
end

local function is_signal(name) return name:find("signal", 1, true) ~= nil end

local function block_area(margin)
  return { { -margin, -margin }, { width + margin, height + margin } }
end

local function key_of(name, position) return name .. "@" .. position.x .. "," .. position.y end

-- ------------------------------------------------------------------ Testfeld

local function prepare_force()
  force = game.forces.player
  if job.technologies then
    for _, name in pairs(job.technologies) do
      local tech = force.technologies[name]
      if tech and not tech.researched then tech.researched = true end
    end
  else
    force.research_all_technologies()
  end
  -- Der Planner darf auch Rezepte einplanen, die erst noch erforscht werden.
  force.enable_all_recipes()
end

local function prepare_surface()
  local size = 2 * math.max(width, height) + 4 * CELL
  surface = game.create_surface(SURFACE, {
    default_enable_all_autoplace_controls = false, peaceful_mode = true, starting_area = 1, width = size, height = size
  })
  surface.generate_with_lab_tiles = true
  surface.always_day = true
  surface.request_to_generate_chunks({ width / 2, height / 2 }, 2 * math.max(job.cellsWide, job.cellsHigh) + 1)
  surface.force_generate_chunk_requests()
end

-- An einem Knoten am Aussenrand fehlt der Arm in den Block hinein (T statt Kreuz). Sagt, ob ein Teil nur zu
-- diesem Arm gehoert. u = Abstand vom Knoten nach innen, v = entlang des Rands, along = der Rand verlaeuft
-- senkrecht, side = +1/-1 fuer die Lage der Diagonalen in diesen Achsen.
local function only_inner_arm(name, direction, u, v, along, side)
  local across = math.abs(v)
  if is_signal(name) then return u > 8 end
  if name == "curved-rail-a" then return u >= 16 or (u == 5 and across == 16) or (u == -5 and across == 18) end
  if name == "curved-rail-b" then return u >= 7 or u == -3 end
  if name == "straight-rail" then
    if direction % 4 == 0 then return (direction % 8 == 0) ~= along end
    local slope = side * (direction % 8 == 6 and 1 or -1)
    return u > 0 or (u == 0 and math.abs(u + 1) + math.abs(v + slope) == across)
  end
  return u > 8
end

-- Ring um alle Zellen: je Zelle kopieren und weglassen, was an den inneren Naehten liegt.
local function ring_layout()
  local wide, high = job.cellsWide, job.cellsHigh
  local layout, seen = {}, {}
  local function place(name, x, y, direction)
    local kind = is_signal(name) and "signal" or name .. direction
    local key = kind .. "@" .. x .. "," .. y
    if seen[key] then return end
    seen[key] = true
    local column, row = math.floor(x / CELL + 0.5), math.floor(y / CELL + 0.5)
    local dx, dy = x - column * CELL, y - row * CELL
    local near_x, near_y = math.abs(dx) <= 22, math.abs(dy) <= 22
    local inner_x, inner_y = near_x and column > 0 and column < wide, near_y and row > 0 and row < high
    local drop, optional = false, false
    if near_x and near_y then
      if inner_x and inner_y then
        drop = true
      elseif inner_y then
        local side = column == 0 and 1 or -1
        drop, optional = only_inner_arm(name, direction, side * dx, dy, true, side), true
      elseif inner_x then
        local side = row == 0 and 1 or -1
        drop, optional = only_inner_arm(name, direction, side * dy, dx, false, side), true
      end
    else
      drop = inner_x or inner_y
    end
    if not drop then
      layout[#layout + 1] = { name = name, x = x, y = y, direction = direction, optional = optional and is_signal(name) }
    end
  end
  for row = 0, high - 1 do
    for column = 0, wide - 1 do
      for name, parts in pairs(ring_parts) do
        for _, part in pairs(parts) do place(name, part[1] + column * CELL, part[2] + row * CELL, part[3]) end
      end
    end
  end
  return layout
end

local function build_ring()
  local layout = ring_layout()
  for pass = 1, 2 do -- Signale brauchen fertige Gleise
    for _, part in pairs(layout) do
      if is_rail(part.name) == (pass == 1) then
        local entity = surface.create_entity { name = part.name, position = { part.x, part.y }, direction = part.direction, force = force }
        if entity and part.optional and #entity.get_connected_rails() == 0 then
          entity.destroy()
        elseif entity then
          ring_units[entity.unit_number] = true
          if entity.type == "electric-pole" then ring_pole = ring_pole or entity end
        end
      end
    end
  end
  -- Der Block haengt sich an die Masten des Rings, also speist die Quelle dort ein, ausserhalb der Zelle.
  local bottom = height - CELL
  ring_pole = surface.find_entities_filtered { area = { { -6, bottom + 30 }, { 1, bottom + 90 } }, type = "electric-pole" }[1] or ring_pole
  local spot = ring_pole and surface.find_non_colliding_position("electric-energy-interface", ring_pole.position, 3, 0.5)
  local source = spot and surface.create_entity { name = "electric-energy-interface", position = spot, force = force }
  if source then
    source.electric_buffer_size = 1e13
    source.power_production = 1e12
    source.energy = 1e13
    ring_units[source.unit_number] = true
  end
end

-- --------------------------------------------------------------- Block bauen

local function revive_ghosts()
  local rails, rest, rolling = {}, {}, {}
  for _, ghost in pairs(surface.find_entities_filtered { area = block_area(MARGIN), type = "entity-ghost" }) do
    local list = is_rail(ghost.ghost_type) and rails or ROLLING[ghost.ghost_type] and rolling or rest
    list[#list + 1] = ghost
  end
  for _, list in ipairs({ rails, rest, rolling }) do
    for _ = 1, 3 do -- manches steht erst, wenn sein Nachbar steht
      local left = {}
      for _, ghost in pairs(list) do
        if ghost.valid then
          local _, entity = ghost.revive { raise_revive = true }
          if not entity and ghost.valid then left[#left + 1] = ghost end
        end
      end
      list = left
    end
  end
end

-- Module und Startvorrat, die sonst Bauroboter bringen. Lok-Treibstoff nicht, damit kein Zug losfaehrt.
local function fill_requests()
  for _, proxy in pairs(surface.find_entities_filtered { area = block_area(MARGIN), type = "item-request-proxy" }) do
    local target = proxy.proxy_target
    if target and target.valid and not ROLLING[target.type] then
      for _, request in pairs(proxy.insert_plan) do
        local id = request.id.name
        local name = type(id) == "string" and id or id.name
        for _, slot in pairs(request.items.in_inventory or {}) do
          local inventory = target.get_inventory(slot.inventory)
          local ok = inventory and slot.stack < #inventory
            and inventory[slot.stack + 1].set_stack { name = name, count = slot.count or 1 }
          if not ok then problem("module", target.name, target, name) end
        end
      end
    end
    proxy.destroy()
  end
end

local function build_block()
  local inventory = game.create_inventory(1)
  inventory.insert { name = "blueprint" }
  local blueprint = inventory[1]
  local code = blueprint.import_stack(job.blueprint)
  if code > 0 or not blueprint.is_blueprint_setup() then
    inventory.destroy()
    problem("import")
    return false
  end
  local wanted = blueprint.get_blueprint_entities() or {}
  blueprint.blueprint_snap_to_grid = { x = CELL, y = CELL }
  blueprint.blueprint_absolute_snapping = true
  blueprint.build_blueprint {
    surface = surface, force = force, position = { CELL / 2, CELL / 2 }, build_mode = defines.build_mode.forced
  }
  inventory.destroy()

  -- Was der Block am Ring aendern wuerde
  for _, entity in pairs(surface.find_entities_filtered { area = block_area(MARGIN), to_be_deconstructed = true }) do
    problem("collision", entity.name, entity)
  end
  for _, entity in pairs(surface.find_entities_filtered { area = block_area(MARGIN), to_be_upgraded = true }) do
    local unit = entity.unit_number
    local _, upgraded = entity.apply_upgrade()
    if upgraded and upgraded.valid and ring_units[unit] then ring_units[upgraded.unit_number] = true end
  end
  revive_ghosts()

  local standing, signal_at = {}, {}
  for _, entity in pairs(surface.find_entities_filtered { area = block_area(MARGIN) }) do
    if entity.type ~= "entity-ghost" then
      standing[key_of(entity.name, entity.position)] = true
      if is_signal(entity.name) then signal_at[key_of("signal", entity.position)] = true end
    end
  end
  for _, part in pairs(wanted) do
    local prototype = prototypes.entity[part.name]
    -- Steht am Ring schon ein anderes Signal, genuegt das.
    local fine = not prototype or ROLLING[prototype.type] or standing[key_of(part.name, part.position)]
      or is_signal(part.name) and signal_at[key_of("signal", part.position)]
    if not fine then problem("unbuilt", part.name, part) end
  end
  fill_requests()
  for _, engine in pairs(surface.find_entities_filtered { area = block_area(MARGIN), type = "locomotive" }) do
    engine.train.manual_mode = true
  end
  return true
end

-- ------------------------------------------------- Bestandsaufnahme nach dem Bau

-- Mitte des ersten Waggons relativ zur Haltestelle
local function wagon_offset(direction)
  if direction == defines.direction.west then return 10, 2 end
  if direction == defines.direction.east then return -10, -2 end
  if direction == defines.direction.north then return -2, 10 end
  return 2, -10
end

local function add_station(stop, wagons)
  local ware = job.stations[stop.backer_name]
  if not ware then
    problem("station", stop.backer_name, stop)
    return
  end
  local dx, dy = wagon_offset(stop.direction)
  local x, y = stop.position.x + dx, stop.position.y + dy
  local kind = ware.type == "fluid" and "fluid-wagon" or "cargo-wagon"
  local wagon
  for _, candidate in pairs(wagons) do
    if candidate.valid and math.abs(candidate.position.x - x) < 1.5 and math.abs(candidate.position.y - y) < 1.5 then
      wagon = candidate
    end
  end
  if wagon and wagon.name ~= kind then
    wagon.destroy()
    wagon = nil
  end
  local lengthwise = dy == 2 or dy == -2
  wagon = wagon or surface.create_entity {
    name = kind, position = { x, y }, direction = lengthwise and defines.direction.east or defines.direction.north, force = force
  }
  if not wagon then
    problem("wagon", stop.backer_name, stop)
    return
  end
  wagon.train.manual_mode = true
  local station = { stop = stop, wagon = wagon, item = ware.item, type = ware.type, role = ware.role, temperature = ware.temperature, moved = 0 }
  if ware.type == "fluid" then
    wagon.clear_fluids()
    station.capacity = wagon.get_fluid_capacity(1)
  else
    station.inventory = wagon.get_inventory(INV.cargo_wagon)
    station.inventory.clear()
  end
  stations[#stations + 1] = station
end

-- Rohrstuecke, an denen Maschinen ein Fluid erwarten, das der Benutzer selbst anschliesst
local function find_open_pipes(entity)
  for i = 1, entity.fluids_count do
    local filter = entity.get_fluid_filter(i)
    local open = filter and job.open[filter.name]
    if open then
      for _, neighbour in pairs(entity.get_fluid_box_neighbours(i) or {}) do
        local pipe, index = neighbour.entity, neighbour.index
        if not CRAFTING[pipe.type] and pipe.has_fluid_segment(index) then
          local id = pipe.get_fluid_segment_id(index)
          open_pipes[id] = open_pipes[id] or { entity = pipe, index = index, item = filter.name, temperature = open.temperature, moved = 0 }
        end
      end
    end
  end
end

local function take_stock_of_block()
  local stops = {}
  for _, entity in pairs(surface.find_entities_filtered { area = block_area(MARGIN) }) do
    if entity.unit_number and not ring_units[entity.unit_number] then
      local type = entity.type
      if BELTS[type] then belts[#belts + 1] = entity
      elseif type == "inserter" then inserters[#inserters + 1] = entity
      elseif type == "container" or type == "logistic-container" then chests[#chests + 1] = entity
      elseif type == "train-stop" then stops[#stops + 1] = entity
      elseif CRAFTING[type] then
        local recipe = entity.get_recipe()
        machines[#machines + 1] = {
          entity = entity, recipe = recipe and recipe.name, status = {}, missing = {}, samples = 0,
          main = recipe ~= nil and recipe.name == job.recipe or type == "furnace" and entity.name == job.building
        }
        find_open_pipes(entity)
      end
      if not ROLLING[type] then
        if entity.fluids_count > 0 then piped[#piped + 1] = entity end
        if entity.prototype.electric_energy_source_prototype and type ~= "electric-pole" and not entity.is_connected_to_electric_network() then
          problem("power", entity.name, entity)
        end
      end
    end
  end
  local wagons = surface.find_entities_filtered { area = block_area(MARGIN), type = { "cargo-wagon", "fluid-wagon", "locomotive" } }
  for _, stop in pairs(stops) do add_station(stop, wagons) end
end

-- ------------------------------------------------------------------- Betrieb

local function serve_items(station)
  local inventory = station.inventory
  if station.role == "request" then
    -- insert nimmt nur, was hineinpasst
    station.moved = station.moved + inventory.insert { name = station.item, count = 1000000 }
  else
    for _, stack in pairs(inventory.get_contents()) do
      if stack.name == station.item then
        station.moved = station.moved + stack.count
      elseif not station.foreign then
        station.foreign = true
        problem("foreign", stack.name, station.stop, station.item)
      end
    end
    inventory.clear()
  end
end

local function serve_fluid(station)
  local wagon = station.wagon
  local fluid = wagon.get_fluid(1)
  if station.role == "request" then
    local room = station.capacity - (fluid and fluid.amount or 0)
    if room > 0 then
      station.moved = station.moved + wagon.insert_fluid { name = station.item, amount = room, temperature = station.temperature }
    end
  elseif fluid then
    if fluid.name == station.item then
      station.moved = station.moved + fluid.amount
    elseif not station.foreign then
      station.foreign = true
      problem("foreign", fluid.name, station.stop, station.item)
    end
    wagon.clear_fluids()
  end
end

local function serve()
  for _, station in pairs(stations) do
    if station.wagon.valid then
      local train = station.wagon.train
      if not train.manual_mode or train.speed ~= 0 then
        train.manual_mode = true
        train.speed = 0
      end
      if station.type == "fluid" then serve_fluid(station) else serve_items(station) end
    end
  end
  for _, open in pairs(open_pipes) do
    if open.entity.valid and open.entity.has_fluid_segment(open.index) then
      local fluid = open.entity.get_fluid_segment_fluid(open.index)
      local capacity = open.entity.get_fluid_segment_capacity(open.index)
      open.moved = open.moved + capacity - (fluid and fluid.amount or 0)
      open.entity.set_fluid_segment_fluid(open.index, { name = open.item, amount = capacity, temperature = open.temperature })
    end
  end
end

local HUNGRY = { item_ingredient_shortage = true, fluid_ingredient_shortage = true, no_ingredients = true }

local function sample()
  for _, machine in pairs(machines) do
    local entity = machine.entity
    if entity.valid then
      local status = STATUS[entity.status] or "unknown"
      machine.last = status
      machine.samples = machine.samples + 1
      machine.status[status] = (machine.status[status] or 0) + 1
      local recipe = HUNGRY[status] and entity.type ~= "furnace" and entity.get_recipe()
      if recipe then
        local input = entity.get_inventory(INV.crafter_input)
        for _, ingredient in pairs(recipe.ingredients) do
          local name = ingredient.name
          local have = ingredient.type == "fluid" and entity.get_fluid_count(name) or input.get_item_count(name)
          if have < ingredient.amount then machine.missing[name] = (machine.missing[name] or 0) + 1 end
        end
      end
    end
  end
end

-- ------------------------------------------------------------------- Messung

local function crafts_of(machine)
  local entity = machine.entity
  return entity.valid and entity.products_finished + entity.crafting_progress % 1 or 0
end

-- Was gerade auf Belts, in Kisten, Rohren und Maschinen liegt. Der Unterschied zwischen zwei Zeitpunkten
-- trennt, was der Block verbraucht oder herstellt, von dem, was nur seine Puffer fuellt.
local function stock()
  local total = {}
  local function add(name, amount) total[name] = (total[name] or 0) + amount end
  local function add_inventory(inventory)
    for _, stack in pairs(inventory and inventory.get_contents() or {}) do add(stack.name, stack.count) end
  end
  for _, belt in pairs(belts) do
    if belt.valid then
      for i = 1, belt.get_max_transport_line_index() do add_inventory(belt.get_transport_line(i)) end
    end
  end
  for _, chest in pairs(chests) do
    if chest.valid then add_inventory(chest.get_inventory(INV.chest)) end
  end
  for _, inserter in pairs(inserters) do
    if inserter.valid and inserter.held_stack.valid_for_read then add(inserter.held_stack.name, inserter.held_stack.count) end
  end
  for _, machine in pairs(machines) do
    local entity = machine.entity
    if entity.valid then
      add_inventory(entity.get_output_inventory())
      add_inventory(entity.get_inventory(INV.crafter_input))
      for name, amount in pairs(entity.get_fluid_contents()) do add(name, amount) end
    end
  end
  local seen = {}
  for _, entity in pairs(piped) do
    if entity.valid then
      for i = 1, entity.fluids_count do
        local id = entity.has_fluid_segment(i) and entity.get_fluid_segment_id(i)
        if id and not seen[id] then
          seen[id] = true
          local fluid = entity.get_fluid_segment_fluid(i)
          if fluid then add(fluid.name, fluid.amount) end
        end
      end
    end
  end
  return total
end

local function begin_phase(name)
  phase, phase_start, steady_since = name, game.tick, nil
  for _, machine in pairs(machines) do
    machine.status, machine.missing, machine.samples, machine.crafts_before = {}, {}, 0, crafts_of(machine)
  end
  for _, station in pairs(stations) do station.moved_before = station.moved end
  for _, open in pairs(open_pipes) do open.moved_before = open.moved end
  stock_before = stock()
end

local function report(name)
  local result = {
    phase = phase, minutes = (game.tick - phase_start) / 3600, totalMinutes = game.tick / 3600,
    problems = problems, machines = {}, stations = {}, stock = {}
  }
  for _, machine in pairs(machines) do
    local entity = machine.entity
    if entity.valid then
      result.machines[#result.machines + 1] = {
        name = entity.name, x = entity.position.x, y = entity.position.y, main = machine.main, recipe = machine.recipe,
        crafts = crafts_of(machine) - (machine.crafts_before or 0), samples = machine.samples,
        status = machine.status, missing = machine.missing, last = machine.last
      }
    end
  end
  for _, station in pairs(stations) do
    result.stations[#result.stations + 1] = {
      item = station.item, type = station.type, role = station.role, amount = station.moved - (station.moved_before or 0)
    }
  end
  for _, open in pairs(open_pipes) do
    result.stations[#result.stations + 1] = {
      item = open.item, type = "fluid", role = "request", amount = open.moved - (open.moved_before or 0)
    }
  end
  if phase == "measure" or phase == "done" then
    local now = stock()
    for item, amount in pairs(now) do result.stock[item] = amount - (stock_before[item] or 0) end
    for item, amount in pairs(stock_before) do
      if not now[item] then result.stock[item] = -amount end
    end
  end
  helpers.write_file(name, helpers.table_to_json(result))
end

local function finish()
  phase = "done"
  report("result.json")
  script.finish_test(true)
end

-- Eingelaufen: jede Maschine war einmal fertig, und an jeder Lieferstation kam etwas an.
local function is_steady()
  for _, machine in pairs(machines) do
    if machine.main and crafts_of(machine) - machine.crafts_before < 1 then return false end
  end
  local delivered = {}
  for _, station in pairs(stations) do
    if station.role == "deliver" then
      delivered[station.item] = (delivered[station.item] or 0) + station.moved
    end
  end
  for _, amount in pairs(delivered) do
    if amount <= 0 then return false end
  end
  return true
end

local function ever_worked()
  for _, machine in pairs(machines) do
    if machine.main and crafts_of(machine) > 0 then return true end
  end
  return false
end

local measure_ticks = job.measureTicks

local function step()
  if phase == "build" then
    take_stock_of_block()
    begin_phase("warmup")
  end
  serve()
  sample()
  local ticks = game.tick - phase_start
  if phase == "warmup" then
    if is_steady() then steady_since = steady_since or game.tick else steady_since = nil end
    if ticks >= job.deadTicks and not ever_worked() then
      -- Da kommt nichts mehr; kurz messen, woran es liegt.
      measure_ticks = math.min(measure_ticks, 1800)
      begin_phase("measure")
    elseif ticks >= job.warmupTicks or steady_since and game.tick - steady_since >= job.graceTicks then
      begin_phase("measure")
    end
  elseif ticks >= measure_ticks then
    finish()
    return
  end
  if game.tick % 600 == 0 then report("progress.json") end
end

local function guarded(action)
  if phase == "done" then return end
  local ok, message = pcall(action)
  if ok then return end
  phase = "done"
  problem("script", nil, nil, tostring(message))
  helpers.write_file("result.json", helpers.table_to_json({
    phase = "done", minutes = 0, totalMinutes = game.tick / 3600, problems = problems, machines = {}, stations = {}, stock = {}
  }))
  script.finish_test(true)
end

script.on_event(defines.events.on_tick, function(event)
  if event.tick == 2 then
    guarded(function()
      prepare_force()
      prepare_surface()
      build_ring()
      if not build_block() then finish() end
    end)
  elseif event.tick > 2 and event.tick % STEP == 0 then
    guarded(step)
  end
end)

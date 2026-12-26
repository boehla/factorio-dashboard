-- Nimmt Blueprints vom Dashboard entgegen und gibt sie einem Spieler.
--
-- Laeuft nur auf Zuruf ueber das Remote-Interface, nie im Tick.

local blueprints = {}

local function rejected(reason, extra)
  local r = extra or {}
  r.result, r.reason = "rejected", reason
  return r
end

--- Verbundene Spieler in fester Reihenfolge.
local function online()
  local list = {}
  for _, p in pairs(game.connected_players) do list[#list + 1] = p end
  table.sort(list, function(a, b) return a.index < b.index end)
  return list
end

--- Ohne Namen nur eindeutig, wenn genau einer spielt. Sonst entscheidet der
--- Aufrufer: ein Blueprint in der falschen Hand ist schlimmer als eine Rueckfrage.
local function choose(name)
  local players = online()
  if name and name ~= "" then
    for _, p in pairs(players) do
      if p.name == name then return p end
    end
    return nil, rejected("player_offline")
  end
  if #players == 1 then return players[1] end
  if #players == 0 then return nil, rejected("no_player") end
  local names = {}
  for i, p in ipairs(players) do names[i] = p.name end
  return nil, rejected("choose_player", { players = names })
end

--- In die Hand, wenn sie sich leeren laesst, sonst ins Inventar.
local function hand_over(player, stack)
  if player.clear_cursor() then
    local cursor = player.cursor_stack
    if cursor and cursor.valid and cursor.set_stack(stack) then return "hand" end
  end
  local inv = player.get_main_inventory()
  local slot = inv and inv.find_empty_stack("blueprint")
  if slot and slot.set_stack(stack) then
    player.print({ "", "[Dashboard] Blueprint in your inventory: ", stack.label or "blueprint" })
    return "inventory"
  end
  return nil
end

--- Ruft `fn` mit dem importierten Blueprint auf; der Zwischenspeicher ist
--- danach wieder weg. Rueckgabe: Import-Code (<= 0 brauchbar) und fn-Ergebnis.
local function with_blueprint(data, fn)
  local temp = game.create_inventory(1)
  local stack = temp[1]
  stack.set_stack("blueprint")
  -- 0 = ok, -1 = mit Abstrichen (z. B. fehlende Prototypen), 1 = gescheitert
  local code = stack.import_stack(data)
  local result = nil
  if code <= 0 and stack.valid_for_read and stack.is_blueprint and stack.is_blueprint_setup() then
    result = fn(stack)
  else
    code = 1
  end
  temp.destroy()
  return code, result
end

--- @param data string Blueprint-String
--- @param player_name string|nil nur noetig, wenn mehrere Spieler online sind
function blueprints.give(data, player_name)
  local player, err = choose(player_name)
  if not player then return err end

  local code, where = with_blueprint(data, function(stack) return hand_over(player, stack) end)
  if code > 0 then return rejected("import_failed") end
  if not where then return rejected("no_space", { player = player.name }) end
  return { result = "ok", where = where, player = player.name, incomplete = code < 0 or nil }
end

-- Ein Mod kann in der Bibliothek keine Eintraege anlegen, nur vorhandene
-- beschreiben. Der Spieler legt deshalb einmal einen Platzhalter mit diesem
-- Namen unter "Game blueprints" ab. Alles andere dort bleibt unangetastet.
local SLOT = "Dashboard"

--- Alle Platzhalter in Bibliotheks-Reihenfolge, auch in Buechern.
local function collect_slots(records, slots)
  local keys = {}
  for k, _ in pairs(records) do keys[#keys + 1] = k end
  table.sort(keys)
  for _, k in ipairs(keys) do
    local rec = records[k]
    if rec.valid and rec.valid_for_write then
      if rec.type == "blueprint-book" then
        collect_slots(rec.contents, slots)
      elseif rec.type == "blueprint" then
        local label = rec.label or ""
        if label == SLOT or label:sub(1, #SLOT + 2) == SLOT .. ": " then slots[#slots + 1] = rec end
      end
    end
  end
  return slots
end

--- Derselbe Block nochmal, sonst ein unbenutzter Platzhalter, sonst der erste.
local function pick_slot(slots, label)
  for _, wanted in ipairs({ label, SLOT }) do
    for _, rec in ipairs(slots) do
      if rec.label == wanted then return rec end
    end
  end
  return slots[1]
end

--- Schreibt den Blueprint in einen Platzhalter unter "Game blueprints".
function blueprints.store(data)
  local slots = collect_slots(game.blueprints, {})
  if #slots == 0 then return rejected("no_slot") end

  local code, info = with_blueprint(data, function(stack)
    local label = SLOT .. ": " .. (stack.label or "blueprint")
    local rec = pick_slot(slots, label)
    local replaced = rec.label
    -- Erst leeren: sonst blieben Parameter des alten Inhalts stehen.
    rec.clear_blueprint()
    rec.set_blueprint_entities(stack.get_blueprint_entities() or {})
    rec.set_blueprint_tiles(stack.get_blueprint_tiles() or {})
    rec.label = label
    if stack.preview_icons then rec.preview_icons = stack.preview_icons end
    rec.blueprint_snap_to_grid = stack.blueprint_snap_to_grid
    rec.blueprint_absolute_snapping = stack.blueprint_absolute_snapping
    if stack.blueprint_position_relative_to_grid then
      rec.blueprint_position_relative_to_grid = stack.blueprint_position_relative_to_grid
    end
    return { label = label, replaced = (replaced ~= SLOT and replaced ~= label) and replaced or nil }
  end)
  if code > 0 then return rejected("import_failed") end
  return { result = "ok", where = "library", label = info.label, replaced = info.replaced, incomplete = code < 0 or nil }
end

return blueprints

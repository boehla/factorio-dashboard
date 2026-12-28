-- Offene Anforderungen: was Requester- und Pufferkisten verlangen, aber nicht
-- bekommen.
--
-- Eine Kiste unter ihrer Sollmenge ist fuer sich genommen normal, meistens ist
-- der Roboter schon unterwegs. Interessant wird es erst, wenn das Netz die Ware
-- gar nicht hat. Deshalb steht der Netzbestand mit in der Meldung; er kann
-- negativ sein (bereits verplante Ware). Die Bewertung macht der Server.

local sweep = require("scripts.sweep")

local job = { name = "requests", per_surface = true, interval = 600 }

local TYPES = { "logistic-container" }

--- So viele Fundorte je Ware reichen, um hinzuspringen.
local MAX_POS = 5

function job.run(st, si, budget)
  if not st.items then
    st.ti, st.slot = 1, 1
    st.items = {}
    st.stock = {}
    st.boxes = 0
  end

  local items, stock = st.items, st.stock

  local spent, done = sweep.registry(st, si, TYPES, budget, function(e)
    local p = e.get_requester_point()
    if not (p and p.enabled) then return end
    local filters = p.filters
    if not filters or not next(filters) then return end
    st.boxes = st.boxes + 1

    local net = e.logistic_network
    if not net then return end

    -- Vorhanden plus im Anflug, je Name und Qualitaet.
    local have = {}
    local function add(list)
      for _, c in pairs(list or {}) do
        local k = c.name .. "/" .. (c.quality or "normal")
        have[k] = (have[k] or 0) + c.count
      end
    end
    local inv = e.get_inventory(defines.inventory.chest)
    if inv then add(inv.get_contents()) end
    local on_site = {}
    for k, v in pairs(have) do on_site[k] = v end
    add(p.targeted_items_deliver)

    for _, f in pairs(filters) do
      local want = f.count or 0
      local quality = f.quality or "normal"
      if type(quality) ~= "string" then quality = quality.name end
      local k = f.name and (f.name .. "/" .. quality)
      if k and want > 0 and (have[k] or 0) < want then
        local sk = net.network_id .. "/" .. k
        if stock[sk] == nil then
          stock[sk] = net.get_item_count{ name = f.name, quality = quality }
        end
        local r = items[f.name]
        if not r then
          r = { boxes = 0, empty = 0, want = 0, missing = 0, unavailable = 0, pos = {} }
          items[f.name] = r
        end
        r.boxes = r.boxes + 1
        r.want = r.want + want
        r.missing = r.missing + want - (have[k] or 0)
        if (on_site[k] or 0) <= 0 then r.empty = r.empty + 1 end
        -- unavailable: Kisten, deren Netz die Ware nicht (mehr) hat.
        if stock[sk] <= 0 then
          r.unavailable = r.unavailable + 1
          if #r.pos < MAX_POS then
            r.pos[#r.pos + 1] = { math.floor(e.position.x), math.floor(e.position.y) }
          end
        end
      end
    end
    return 4
  end)

  if not done then return spent, nil end

  for _, r in pairs(items) do
    if #r.pos == 0 then r.pos = nil end
  end
  local surface = game.surfaces[si]
  local payload = {
    surface = surface and surface.name or tostring(si),
    boxes = st.boxes,
    items = next(items) and items or nil
  }
  st.items, st.stock, st.boxes = nil, nil, nil
  return spent, payload
end

return job

using System.Text.Json;
using System.Text.Json.Nodes;
using Fdash.Analysis.Blueprints.Layout;

namespace Fdash.Analysis.Blueprints;

/// <summary>Ein Zug, der an seiner Station im Blueprint steht: eine Lok, ein Waggon.</summary>
public sealed record BlockTrain(string Group, JsonArray Records, JsonArray Interrupts, string Locomotive, string Wagon, string? Fuel, IReadOnlyList<int> FuelStacks) {
    /// <summary>Fahrplan mit zwei Halten: laden bis voll, abladen bis leer.</summary>
    public static JsonArray Shuttle(string load, string unload) => new JsonArray(stop(load, "full"), stop(unload, "empty"));

    private static JsonObject stop(string station, string until) => new JsonObject {
        ["station"] = station,
        ["wait_conditions"] = new JsonArray(new JsonObject { ["type"] = until, ["compare_type"] = "and" })
    };
}

/// <summary>
/// Setzt den Stationsteil eines City Blocks aus fertigen Modulen zusammen.
///
/// Eine Zelle misst 128 x 128 Tiles, der Gleisring darum liegt schon. Die Module stammen aus den gebauten Bloecken des
/// Saves (docs/blueprint-generator-machbarkeit.md), ihre Koordinaten sind relativ
/// zur Haltestelle. Von unten nach oben gestapelt sitzt die letzte Haltestelle
/// immer auf derselben Hoehe, darunter liegt fuer alle Bloecke dieselbe Anbindung.
/// </summary>
public sealed class StationBlockBuilder {
    private const int cellSize = 128;
    // Halbe Zelle: Im Save liegt ein Teil der Gleisringe um 64 versetzt. Der Block landet mit seiner linken oberen
    // Ecke in dem Rasterfeld, auf das die Maus zeigt.
    private const int gridSize = 64;
    private const int stopX = 55;
    private const int lowestStopY = 93;
    private const int gapAboveFluid = 6;
    private const int gapAboveItem = 8;
    // Hoeher hinauf stiesse die oberste Schleife an den Gleisring.
    private const int highestStopY = 10;
    // In einem hohen Block waere Platz fuer mehr, aber alle Zuege teilen sich eine Einfahrt.
    private const int mostStops = 16;
    // Ein Zug faehrt erst selbst los, wenn diese Menge ganz geliefert ist. Mehr
    // als die 45, unter denen die Interrupts tanken schicken, aber nicht viel mehr.
    private const string pole = "medium-electric-pole";
    private const string lamp = "small-lamp";
    private const string pipeToGround = "pipe-to-ground";
    // Erste Spalte rechts der Schleifengleise und ihrer Signale.
    private const int rightOfLoops = 89;
    private const double poleReach = 9;
    /// <summary>So weit reichen die Kurven des Gleisrings vom Zellrand in die Ecken.</summary>
    internal const int FieldCorner = 12;
    private const int copperWire = 5;
    // Factorio 2.1.28, der Stand der Module.
    private const long gameVersion = 562954250223620;

    private static readonly Lazy<JsonObject> modules = new Lazy<JsonObject>(loadModules);

    private readonly List<(BlockStation Station, BlockTrain? Train)> slots = new List<(BlockStation, BlockTrain?)>();
    private readonly JsonArray entities = new JsonArray();
    private readonly List<(int A, int PortA, int B, int PortB)> wires = new List<(int, int, int, int)>();
    private readonly Dictionary<(string, double, double, int), int> placed = new Dictionary<(string, double, double, int), int>();
    private readonly List<(int Id, double X, double Y)> poles = new List<(int, double, double)>();
    private readonly List<Tile> lamps = new List<Tile>();
    private readonly JsonArray schedules = new JsonArray();
    private readonly JsonArray couplings = new JsonArray();
    private readonly bool production;
    private readonly bool[,] taken;
    // Die Stationen stehen in der untersten Zelle; darueber beginnt das Feld entsprechend hoeher.
    private readonly int shift;
    private List<int>? heights;

    /// <param name="production">
    /// Der Block bekommt auch Maschinen: Belts und Rohre der Stationen enden dann gleich rechts der Schleifen,
    /// damit der <see cref="BlockLayouter"/> dort anschliessen kann.
    /// </param>
    /// <param name="cellsWide">Zellen nebeneinander; die Stationen stehen links unten.</param>
    /// <param name="cellsHigh">Zellen uebereinander. Die Gleise zwischen den Zellen muss der Benutzer entfernen.</param>
    public StationBlockBuilder(bool production = false, int cellsWide = 1, int cellsHigh = 1) {
        this.production = production;
        taken = new bool[cellsWide * cellSize, cellsHigh * cellSize];
        shift = (cellsHigh - 1) * cellSize;
    }

    public int EntityCount => entities.Count;

    /// <summary>Ob so viele Haltestellen uebereinander Platz haben.</summary>
    public static bool Holds(int items, int fluids, int cellsHigh = 1) {
        int height = items * gapAboveItem + fluids * gapAboveFluid - (fluids > 0 ? gapAboveFluid : gapAboveItem);
        return items + fluids <= mostStops && lowestStopY + (cellsHigh - 1) * cellSize - height >= highestStopY;
    }

    /// <summary>Haengt eine Station unten an; die Reihenfolge der Aufrufe ist die Reihenfolge im Block.</summary>
    public void Add(BlockStation station, BlockTrain? train) => slots.Add((station, train));

    private void placeStations() {
        if(heights != null) return;
        heights = new List<int>();
        placeModule("base", 0, shift, null);
        int y = shift + lowestStopY;
        for(int i = slots.Count - 1; i >= 0; i--) {
            heights.Insert(0, y);
            y -= slots[i].Station.Type == "fluid" ? gapAboveFluid : gapAboveItem;
        }
        for(int i = 0; i < slots.Count; i++) {
            BlockStation s = slots[i].Station;
            bool deliver = s.Role == BlockStation.Deliver, fluid = s.Type == "fluid";
            placeModule((deliver ? "deliver" : "request") + (fluid ? "Fluid" : "Item"), stopX, heights[i], s);
            // Gegenstueck zum Tunnel unter den Schleifengleisen; ohne Maschinen setzt es der Benutzer selbst.
            if(production && deliver && fluid) {
                append(new JsonObject { ["name"] = pipeToGround, ["position"] = position(90.5, heights[i] + 5.5), ["direction"] = 4 });
                taken[90, heights[i] + 5] = true;
            }
        }
    }

    /// <summary>Was rechts und oberhalb der Stationen frei ist und wo ihre Belts und Rohre ankommen.</summary>
    /// <param name="stops">Dieselben Haltestellen, die mit <see cref="Add"/> angehaengt wurden.</param>
    internal Ground Survey(IReadOnlyList<Stop> stops) {
        placeStations();
        List<Terminal> terminals = new List<Terminal>();
        for(int i = 0; i < stops.Count; i++) {
            LayoutWare w = stops[i].Ware;
            Tile at = w.Fluid ? new Tile(91, heights![i] + 5)
                : w.Output ? new Tile(99, heights![i] + 5) : new Tile(rightOfLoops, heights![i] + 4);
            terminals.Add(new Terminal(stops[i], at));
            // Die Luecken zwischen den Pufferkisten gehoeren der Station, auch wenn dort noch ein Rohr durchpasste.
            if(!w.Fluid && w.Output) {
                for(int x = rightOfLoops; x < 100; x++) for(int y = 4; y <= 10; y++) taken[x, heights![i] + y] = true;
            }
        }
        // In den aeusseren Ecken liegen die Kurven des Gleisrings und ihre Signale.
        for(int x = 0; x < FieldCorner; x++) {
            for(int y = 0; y < FieldCorner; y++) {
                foreach(int cx in new[] { x, taken.GetLength(0) - 1 - x }) foreach(int cy in new[] { y, taken.GetLength(1) - 1 - y }) taken[cx, cy] = true;
            }
        }
        return new Ground {
            Taken = taken,
            TopLimit = (heights!.Count > 0 ? heights[0] : shift + lowestStopY) - 4,
            Terminals = terminals,
            Poles = poles.Select(p => (p.X, p.Y)).ToList()
        };
    }

    /// <summary>Uebernimmt die fertig gerechneten Maschinen, Belts und Rohre.</summary>
    /// <param name="omitted">Plaetze in der Liste der Teile, die nicht mit in den Blueprint sollen.</param>
    internal void AddProduction(LayoutResult layout, IReadOnlySet<int>? omitted = null) {
        placeStations();
        Dictionary<int, int> ids = new Dictionary<int, int>();
        for(int i = 0; i < layout.Entities.Count; i++) {
            if(omitted?.Contains(i) == true) continue;
            LayoutEntity p = layout.Entities[i];
            JsonObject e = p.Extra?.DeepClone().AsObject() ?? new JsonObject();
            e["name"] = p.Name;
            e["position"] = position(p.X, p.Y);
            if(p.Direction != 0) e["direction"] = p.Direction;
            int id = ids[i] = append(e);
            if(p.Name == pole) poles.Add((id, p.X, p.Y));
        }
        foreach(LayoutWire w in layout.Wires) {
            if(ids.TryGetValue(w.A, out int a) && ids.TryGetValue(w.B, out int b)) wires.Add((a, w.PortA, b, w.PortB));
        }
        lamps.AddRange(layout.Lamps);
    }

    public JsonObject Build(string label, string icon, string iconType) {
        placeStations();
        for(int i = 0; i < slots.Count; i++) {
            if(slots[i].Train == null) continue;
            placeTrain(slots[i].Train!, heights![i], false);
            if(slots[i].Station.TrainsPerStop > 1) placeTrain(slots[i].Train!, heights![i], true);
        }
        connectPoles();
        foreach(Tile t in lamps) append(new JsonObject { ["name"] = lamp, ["position"] = position(t.X + 0.5, t.Y + 0.5) });

        JsonObject signal = new JsonObject { ["name"] = icon };
        if(iconType != "item") signal["type"] = iconType;
        JsonArray wireList = new JsonArray();
        foreach((int a, int portA, int b, int portB) in wires.Distinct()) wireList.Add(new JsonArray(a, portA, b, portB));
        JsonObject blueprint = new JsonObject {
            ["label"] = label,
            ["icons"] = new JsonArray(new JsonObject { ["signal"] = signal, ["index"] = 1 }),
            ["entities"] = entities,
            ["wires"] = wireList,
            ["item"] = "blueprint",
            ["version"] = gameVersion,
            ["snap-to-grid"] = new JsonObject { ["x"] = gridSize, ["y"] = gridSize },
            ["absolute-snapping"] = true
        };
        if(schedules.Count > 0) {
            blueprint["schedules"] = schedules;
            blueprint["stock_connections"] = couplings;
        }
        return new JsonObject { ["blueprint"] = blueprint };
    }

    private void placeModule(string name, double dx, double dy, BlockStation? station) {
        JsonObject module = modules.Value[name]!.AsObject();
        Dictionary<int, int> ids = new Dictionary<int, int>();
        foreach(JsonNode? node in module["entities"]!.AsArray()) {
            JsonObject e = node!.DeepClone().AsObject();
            int id = (int)e["id"]!;
            e.Remove("id");
            string kind = (string)e["name"]!;
            double x = (double)e["position"]!["x"]! + dx, y = (double)e["position"]!["y"]! + dy;
            int direction = e["direction"] == null ? 0 : (int)e["direction"]!;
            if(production && station != null && station.Role == BlockStation.Request
                && x > (station.Type == "fluid" ? 91 : rightOfLoops)) continue;

            // Benachbarte Module teilen sich Gleise und Masten.
            (string, double, double, int) key = (kind, x, y, direction);
            if(placed.TryGetValue(key, out int existing)) {
                ids[id] = existing;
                continue;
            }
            e["position"] = position(x, y);
            if(kind == "train-stop" && station != null) {
                e["station"] = station.Station;
                e["manual_trains_limit"] = station.TrainsPerStop;
            }
            ids[id] = placed[key] = append(e);
            if(kind == pole) poles.Add((ids[id], x, y));
            occupy(kind, x, y, direction);
        }
        foreach(JsonNode? w in module["wires"]!.AsArray()) {
            wires.Add((ids[(int)w![0]!], (int)w[1]!, ids[(int)w[2]!], (int)w[3]!));
        }
    }

    // Nur grob: Der Layouter baut ohnehin nicht zwischen den Gleisen, hier geht es um deren Raender.
    private void occupy(string kind, double x, double y, int direction) {
        double w = 1, h = 1;
        if(kind.StartsWith("curved-rail", StringComparison.Ordinal)) w = h = 4;
        else if(kind == "straight-rail" || kind == "train-stop") w = h = 2;
        else if(kind == "storage-tank" || kind == "py-ze") w = h = 3;
        else if(kind == "splitter") (w, h) = direction % 8 == 4 ? (1, 2) : (2, 1);
        else if(kind == "pump" || kind.EndsWith("-combinator", StringComparison.Ordinal)) w = h = 2;
        for(int i = (int)Math.Floor(x - w / 2); i < x + w / 2; i++) {
            for(int j = (int)Math.Floor(y - h / 2); j < y + h / 2; j++) {
                if(i >= 0 && j >= 0 && i < taken.GetLength(0) && j < taken.GetLength(1)) taken[i, j] = true;
            }
        }
    }

    /// <param name="waiting">Der zweite Zug: Er steht hinter dem ersten vor dessen Signal, der Waggon schon in der Kurve.
    /// Die Lage ist an wartenden Zuegen im Save gemessen.</param>
    private void placeTrain(BlockTrain train, int stopY, bool waiting) {
        JsonObject loco = new JsonObject {
            ["name"] = train.Locomotive, ["position"] = position(stopX + (waiting ? 17 : 3), stopY + 2), ["orientation"] = 0.75
        };
        if(train.Fuel != null && train.FuelStacks.Count > 0) {
            loco["items"] = new JsonArray(new JsonObject {
                ["id"] = new JsonObject { ["name"] = train.Fuel },
                ["items"] = new JsonObject {
                    ["in_inventory"] = new JsonArray(train.FuelStacks.Select((n, i) => (JsonNode)new JsonObject { ["inventory"] = 1, ["stack"] = i, ["count"] = n }).ToArray())
                }
            });
        }
        int front = append(loco);
        int back = append(new JsonObject {
            ["name"] = train.Wagon, ["position"] = waiting ? position(stopX + 23.796875, stopY + 3.1328125) : position(stopX + 10, stopY + 2),
            ["orientation"] = waiting ? 0.31518 : 0.25
        });
        couplings.Add(new JsonObject { ["stock"] = front, ["back"] = back });
        couplings.Add(new JsonObject { ["stock"] = back, ["back"] = front });
        schedules.Add(new JsonObject {
            ["locomotives"] = new JsonArray(front),
            ["schedule"] = new JsonObject {
                ["records"] = train.Records.DeepClone(),
                ["group"] = train.Group,
                ["interrupts"] = train.Interrupts.DeepClone()
            }
        });
    }

    /// <summary>
    /// Verbindet die Stromnetze der Module ueber die kuerzesten Strecken zu einem.
    /// Kabel aus einem Blueprint gelten woertlich; was hier fehlt, bleibt ohne Strom.
    /// </summary>
    private void connectPoles() {
        Dictionary<int, int> parent = poles.ToDictionary(p => p.Id, p => p.Id);
        int root(int id) {
            while(parent[id] != id) id = parent[id];
            return id;
        }
        foreach((int a, int portA, int b, int portB) in wires) {
            if(portA == copperWire && portB == copperWire && parent.ContainsKey(a) && parent.ContainsKey(b)) parent[root(a)] = root(b);
        }
        List<(double Distance, int A, int B)> spans = new List<(double, int, int)>();
        for(int i = 0; i < poles.Count; i++) {
            for(int j = i + 1; j < poles.Count; j++) {
                double distance = Math.Sqrt(Math.Pow(poles[i].X - poles[j].X, 2) + Math.Pow(poles[i].Y - poles[j].Y, 2));
                if(distance <= poleReach) spans.Add((distance, poles[i].Id, poles[j].Id));
            }
        }
        spans.Sort();
        foreach((double _, int a, int b) in spans) {
            if(root(a) == root(b)) continue;
            parent[root(a)] = root(b);
            wires.Add((a, copperWire, b, copperWire));
        }
    }

    private int append(JsonObject entity) {
        int number = entities.Count + 1;
        entity["entity_number"] = number;
        entities.Add(entity);
        return number;
    }

    private static JsonObject position(double x, double y) => new JsonObject { ["x"] = x, ["y"] = y };

    private static JsonObject loadModules() {
        using(Stream? resource = typeof(StationBlockBuilder).Assembly.GetManifestResourceStream("station-block.json")) {
            return JsonNode.Parse(resource ?? throw new InvalidOperationException("station-block.json is not embedded"))!.AsObject();
        }
    }
}

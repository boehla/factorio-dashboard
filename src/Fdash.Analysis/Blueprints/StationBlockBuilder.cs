using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fdash.Analysis.Blueprints;

/// <summary>Ein Zug, der an seiner Station im Blueprint steht: eine Lok, ein Waggon.</summary>
public sealed record BlockTrain(string Group, JsonArray Records, JsonArray Interrupts, string Locomotive, string Wagon, string? Fuel) {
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
/// Eine Zelle misst 128 x 128 Tiles und liegt auf dem absoluten Raster; der
/// Gleisring darum liegt schon. Die Module stammen aus den gebauten Bloecken des
/// Saves (docs/blueprint-generator-machbarkeit.md), ihre Koordinaten sind relativ
/// zur Haltestelle. Von unten nach oben gestapelt sitzt die letzte Haltestelle
/// immer auf derselben Hoehe, darunter liegt fuer alle Bloecke dieselbe Anbindung.
/// </summary>
public sealed class StationBlockBuilder {
    /// <summary>So viele Stationen sind in einem Block tatsaechlich belegt.</summary>
    public const int MaxStations = 10;

    private const int cellSize = 128;
    private const int stopX = 55;
    private const int lowestStopY = 93;
    private const int gapAboveFluid = 6;
    private const int gapAboveItem = 8;
    // Ein Zug faehrt erst selbst los, wenn diese Menge ganz geliefert ist. Mehr
    // als die 45, unter denen die Interrupts tanken schicken, aber nicht viel mehr.
    private const int startFuel = 50;
    private const string pole = "medium-electric-pole";
    private const double poleReach = 9;
    private const int copperWire = 5;
    // Factorio 2.1.28, der Stand der Module.
    private const long gameVersion = 562954250223620;

    private static readonly Lazy<JsonObject> modules = new Lazy<JsonObject>(loadModules);

    private readonly List<(BlockStation Station, BlockTrain? Train)> slots = new List<(BlockStation, BlockTrain?)>();
    private readonly JsonArray entities = new JsonArray();
    private readonly List<(int A, int PortA, int B, int PortB)> wires = new List<(int, int, int, int)>();
    private readonly Dictionary<(string, double, double, int), int> placed = new Dictionary<(string, double, double, int), int>();
    private readonly List<(int Id, double X, double Y)> poles = new List<(int, double, double)>();
    private readonly JsonArray schedules = new JsonArray();
    private readonly JsonArray couplings = new JsonArray();

    public int EntityCount => entities.Count;

    /// <summary>Haengt eine Station unten an; die Reihenfolge der Aufrufe ist die Reihenfolge im Block.</summary>
    public void Add(BlockStation station, BlockTrain? train) => slots.Add((station, train));

    public JsonObject Build(string label, string icon, string iconType) {
        placeModule("base", 0, 0, null);
        int y = lowestStopY;
        List<int> heights = new List<int>();
        for(int i = slots.Count - 1; i >= 0; i--) {
            heights.Insert(0, y);
            y -= slots[i].Station.Type == "fluid" ? gapAboveFluid : gapAboveItem;
        }
        for(int i = 0; i < slots.Count; i++) {
            BlockStation s = slots[i].Station;
            placeModule((s.Role == BlockStation.Deliver ? "deliver" : "request") + (s.Type == "fluid" ? "Fluid" : "Item"),
                stopX, heights[i], s);
            if(slots[i].Train != null) placeTrain(slots[i].Train!, heights[i]);
        }
        connectPoles();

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
            ["snap-to-grid"] = new JsonObject { ["x"] = cellSize, ["y"] = cellSize },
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

            // Benachbarte Module teilen sich Gleise und Masten.
            (string, double, double, int) key = (kind, x, y, direction);
            if(placed.TryGetValue(key, out int existing)) {
                ids[id] = existing;
                continue;
            }
            e["position"] = position(x, y);
            if(kind == "train-stop" && station != null) {
                e["station"] = station.Station;
                e["manual_trains_limit"] = 1;
            }
            ids[id] = placed[key] = append(e);
            if(kind == pole) poles.Add((ids[id], x, y));
        }
        foreach(JsonNode? w in module["wires"]!.AsArray()) {
            wires.Add((ids[(int)w![0]!], (int)w[1]!, ids[(int)w[2]!], (int)w[3]!));
        }
    }

    private void placeTrain(BlockTrain train, int stopY) {
        JsonObject loco = new JsonObject {
            ["name"] = train.Locomotive, ["position"] = position(stopX + 3, stopY + 2), ["orientation"] = 0.75
        };
        if(train.Fuel != null) {
            loco["items"] = new JsonArray(new JsonObject {
                ["id"] = new JsonObject { ["name"] = train.Fuel },
                ["items"] = new JsonObject {
                    ["in_inventory"] = new JsonArray(new JsonObject { ["inventory"] = 1, ["stack"] = 0, ["count"] = startFuel })
                }
            });
        }
        int front = append(loco);
        int back = append(new JsonObject {
            ["name"] = train.Wagon, ["position"] = position(stopX + 10, stopY + 2), ["orientation"] = 0.25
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

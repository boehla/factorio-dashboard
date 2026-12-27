using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fdash.Analysis.Blueprints;

/// <summary>Eine Zuggruppe: ein Fahrplan, den sich alle ihre Zuege teilen.</summary>
public sealed class TrainGroup {
    public string Name { get; init; } = "";
    public int Trains { get; init; }
    /// <summary>Zusammensetzung des ersten Zugs, Lok zuerst.</summary>
    public List<string> Cars { get; init; } = new List<string>();
    public string? Fuel { get; init; }
    /// <summary>Fahrplan im Format des Blueprint-Strings.</summary>
    public JsonArray Records { get; init; } = new JsonArray();
    public JsonArray Interrupts { get; init; } = new JsonArray();
    /// <summary>Stationsnamen des Fahrplans in Reihenfolge.</summary>
    public List<string> Stations { get; init; } = new List<string>();

    /// <summary>Faehrt die Gruppe diese Ware? Entscheidend ist, wo sie laedt; der Gruppenname hilft nach.</summary>
    public bool Carries(string item, string type) {
        foreach(string station in Stations) {
            StationLabel label = StationNames.Parse(station);
            if(label.Provides && label.Item == item && label.Type == type) return true;
        }
        StationLabel own = StationNames.Parse(Name);
        return own.Item == item && own.Type == type;
    }
}

/// <summary>Liest den Job <c>train_groups</c> (Mod 0.5.0).</summary>
public sealed class TrainGroupIndex {
    public static readonly TrainGroupIndex Empty = new TrainGroupIndex(default);

    private readonly List<TrainGroup> groups = new List<TrainGroup>();

    /// <summary>False: der Mod hat (noch) keine Gruppen gemeldet.</summary>
    public bool Known { get; }

    public IReadOnlyList<TrainGroup> Groups => groups;

    /// <summary>Interrupts und Treibstoff der meisten Zuege — die Vorlage fuer eine neue Gruppe.</summary>
    public JsonArray CommonInterrupts { get; } = new JsonArray();
    public string? CommonFuel { get; }
    /// <summary>Brennstoff -&gt; Zuege, die damit fahren.</summary>
    public IReadOnlyDictionary<string, int> FuelUse { get; } = new Dictionary<string, int>();

    public TrainGroupIndex(JsonElement payload) {
        Known = Json.Sub(payload, "groups").ValueKind == JsonValueKind.Object;
        List<JsonArray> sets = new List<JsonArray>();
        foreach(JsonElement set in Json.Array(payload, "interrupt_sets")) sets.Add(interrupts(set));

        Dictionary<int, int> setUse = new Dictionary<int, int>();
        Dictionary<string, int> fuelUse = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach(JsonProperty p in Json.Object(payload, "groups")) {
            // Lua zaehlt ab 1; 0 heisst: keine Interrupts.
            int set = Json.Int(p.Value, "interrupts");
            TrainGroup g = new TrainGroup {
                Name = p.Name,
                Trains = Json.Int(p.Value, "trains"),
                Cars = Json.Array(p.Value, "cars").Select(c => c.GetString() ?? "").ToList(),
                Fuel = Json.Str(p.Value, "fuel") is { Length: > 0 } fuel ? fuel : null,
                Records = records(p.Value, "records"),
                Interrupts = set >= 1 && set <= sets.Count ? sets[set - 1] : new JsonArray(),
                Stations = Json.Array(p.Value, "records").Select(r => Json.Str(r, "station")).ToList()
            };
            groups.Add(g);
            setUse[set] = setUse.GetValueOrDefault(set) + g.Trains;
            if(g.Fuel != null) fuelUse[g.Fuel] = fuelUse.GetValueOrDefault(g.Fuel) + g.Trains;
        }
        groups.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

        int common = setUse.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Select(kv => kv.Key).FirstOrDefault();
        if(common >= 1 && common <= sets.Count) CommonInterrupts = sets[common - 1];
        FuelUse = fuelUse;
        CommonFuel = fuelUse.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key).FirstOrDefault();
    }

    private static JsonArray interrupts(JsonElement set) {
        JsonArray list = new JsonArray();
        if(set.ValueKind != JsonValueKind.Array) return list;
        foreach(JsonElement i in set.EnumerateArray()) {
            list.Add(new JsonObject {
                ["name"] = Json.Str(i, "name"),
                ["conditions"] = copy(Json.Sub(i, "conditions")),
                ["targets"] = records(i, "targets"),
                ["inside_interrupt"] = Json.Bool(i, "inside_interrupt")
            });
        }
        return list;
    }

    private static JsonArray records(JsonElement owner, string prop) {
        JsonArray list = new JsonArray();
        foreach(JsonElement r in Json.Array(owner, prop)) {
            list.Add(new JsonObject {
                ["station"] = Json.Str(r, "station"),
                ["wait_conditions"] = copy(Json.Sub(r, "wait_conditions"))
            });
        }
        return list;
    }

    // Eine leere Lua-Tabelle kommt als {} an, der Blueprint braucht dann [].
    private static JsonArray copy(JsonElement e) =>
        e.ValueKind == JsonValueKind.Array ? JsonArray.Create(e.Clone())! : new JsonArray();
}

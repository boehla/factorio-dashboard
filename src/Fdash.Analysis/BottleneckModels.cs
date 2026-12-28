using System.Text.Json;

namespace Fdash.Analysis;

/// <summary>Kartenposition in Kacheln.</summary>
public readonly record struct MapPos(int X, int Y) {
    public double DistanceTo(MapPos other) {
        double dx = X - other.X, dy = Y - other.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}

/// <summary>Eine Stufe auf dem Weg von der wartenden Ware zur Ursache.</summary>
public sealed record BottleneckStep {
    public string Item { get; init; } = "";
    /// <summary>Was diese Stufe bremst, als kurzer Satz.</summary>
    public string Note { get; init; } = "";
}

/// <summary>Eine Ware, auf die etwas wartet, weil die Ursache nicht behoben ist.</summary>
public sealed record BlockedItem {
    public string Item { get; init; } = "";
    public int Trains { get; init; }
    public int Chests { get; init; }
    public bool Research { get; init; }
    /// <summary>Laengste Wartezeit in Spielsekunden.</summary>
    public long WaitSeconds { get; init; }
    /// <summary>Von der wartenden Ware bis zur Ursache, beide eingeschlossen.</summary>
    public List<BottleneckStep> Chain { get; init; } = new List<BottleneckStep>();
}

/// <summary>Eine Ursache: das Item, bei dem man anpacken muss.</summary>
public sealed record Bottleneck {
    public string Item { get; init; } = "";
    /// <summary>
    /// too_few | mined | not_produced | not_started | blocked | burnt_output | inserter | transport | power | fuel |
    /// depleted | disabled | cycle
    /// </summary>
    public string Kind { get; init; } = "";
    public string Reason { get; init; } = "";
    public string Action { get; init; } = "";
    /// <summary>Kein Fall fuer die Hauptliste: nur einzelne Kisten, oder ein Block, der noch nicht in Betrieb ist.</summary>
    public bool Minor { get; init; }
    public double Score { get; init; }
    public int Machines { get; init; }
    public int Disabled { get; init; }
    /// <summary>Auslastung 0..1 der Hersteller, null wenn nicht bestimmbar.</summary>
    public double? Utilization { get; init; }
    public double ProducedPerMin { get; init; }
    public double ConsumedPerMin { get; init; }
    public MapPos? Position { get; init; }
    public int Trains { get; init; }
    public int Chests { get; init; }
    public bool Research { get; init; }
    public List<BlockedItem> Blocked { get; init; } = new List<BlockedItem>();
}

/// <summary>Eine Ware, die Requester-Kisten nicht bekommen.</summary>
public sealed record UndeliveredItem {
    public string Item { get; init; } = "";
    public int Chests { get; init; }
    public int Empty { get; init; }
    public double Missing { get; init; }
    public string Root { get; init; } = "";
    public string RootKind { get; init; } = "";
    public List<MapPos> Positions { get; init; } = new List<MapPos>();
}

/// <summary>Ein Zug mit gemischter Ladung, der nie voll wird und deshalb nie losfaehrt.</summary>
public sealed record MixedTrain {
    public long Id { get; init; }
    public string Station { get; init; } = "";
    public long WaitSeconds { get; init; }
    public MapPos Position { get; init; }
    public List<TrainCargo> Cargo { get; init; } = new List<TrainCargo>();
}

public sealed record BottleneckReport {
    public string Surface { get; init; } = "";
    /// <summary>Falsch, solange der Mod aelter als 0.8.0 ist: dann fehlen Kisten und Standorte.</summary>
    public bool Detailed { get; init; }
    /// <summary>Das Spiel tickt kaum: auf einem Server ohne Spieler ist das die Pause.</summary>
    public bool Paused { get; init; }
    /// <summary>Spielminuten, ueber die die Auslastung gemessen ist.</summary>
    public int WindowMinutes { get; init; }
    public int WaitingTrains { get; init; }
    public List<Bottleneck> Roots { get; init; } = new List<Bottleneck>();
    public List<UndeliveredItem> Undelivered { get; init; } = new List<UndeliveredItem>();
    public List<MixedTrain> MixedTrains { get; init; } = new List<MixedTrain>();
}

/// <summary>Maschinen mit demselben Rezept in derselben Kartenzelle, ein Messpunkt.</summary>
internal sealed record SiteSample {
    public string Key { get; init; } = "";
    public string Recipe { get; init; } = "";
    public MapPos? Position { get; init; }
    public int Machines { get; init; }
    /// <summary>Maschinen, die schon mindestens einmal etwas fertiggestellt haben.</summary>
    public int EverRun { get; init; }
    public double Done { get; init; }
    public double Speed { get; init; }
    public bool Mine { get; init; }
    public List<string>? MinedProducts { get; init; }
    public Dictionary<string, int> Status { get; init; } = new Dictionary<string, int>();
    public Dictionary<string, double> Missing { get; init; } = new Dictionary<string, double>();
    public Dictionary<string, double> Near { get; init; } = new Dictionary<string, double>();
    public Dictionary<string, double> Full { get; init; } = new Dictionary<string, double>();

    /// <summary>Aus dem Job <c>sites</c> (Mod 0.8.0).</summary>
    public static List<SiteSample> Read(JsonElement data) {
        List<SiteSample> list = new List<SiteSample>();
        foreach(JsonElement s in Json.Array(data, "sites")) {
            string recipe = Json.Str(s, "r");
            MapPos pos = new MapPos(Json.Int(s, "x"), Json.Int(s, "y"));
            bool mine = recipe.StartsWith("mine:", StringComparison.Ordinal);
            list.Add(new SiteSample {
                // Die Lage ist der Mittelwert der Maschinen und wandert beim Ausbau; die Zelle bleibt.
                Key = $"{recipe}|{Math.Floor(pos.X / 64.0)}|{Math.Floor(pos.Y / 64.0)}",
                Recipe = recipe,
                Position = pos,
                Machines = Json.Int(s, "n"),
                EverRun = Json.Int(s, "run"),
                Done = Json.Num(s, "done"),
                Speed = Json.Num(s, "speed"),
                Mine = mine,
                MinedProducts = mine ? Json.StrList(s, "out") : null,
                Status = Json.IntMap(s, "st"),
                Missing = Json.NumMap(s, "miss"),
                Near = Json.NumMap(s, "near"),
                Full = Json.NumMap(s, "full")
            });
        }
        return list;
    }

    /// <summary>
    /// Ersatz fuer aeltere Mods: der Job <c>assemblers</c> kennt weder Standort noch Zyklen, reicht aber fuer
    /// eine grobe Kette.
    /// </summary>
    public static List<SiteSample> ReadLegacy(JsonElement assemblers) {
        List<SiteSample> list = new List<SiteSample>();
        foreach(JsonProperty g in Json.Object(assemblers, "by_item")) {
            string recipe = "";
            int most = 0;
            foreach(KeyValuePair<string, int> r in Json.IntMap(g.Value, "recipes")) {
                if(r.Value > most) { most = r.Value; recipe = r.Key; }
            }
            if(recipe.Length == 0) continue;
            int total = Json.Int(g.Value, "total");
            int starving = Json.Int(g.Value, "starving");
            // Die alten Werte sind Fehlmengen, keine Maschinen. Fuer die Rangfolge genuegt der Anteil.
            Dictionary<string, double> amounts = Json.NumMap(g.Value, "missing");
            double sum = amounts.Values.Sum();
            Dictionary<string, double> missing = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach(KeyValuePair<string, double> a in amounts) missing[a.Key] = sum > 0 ? starving * a.Value / sum : 0;
            list.Add(new SiteSample {
                Key = g.Name, Recipe = recipe, Machines = total, EverRun = total,
                Status = Json.IntMap(g.Value, "status"), Missing = missing
            });
        }
        return list;
    }
}

/// <summary>Ein Standort, ueber das Messfenster gemittelt. Alle Anteile sind Maschinen im Schnitt.</summary>
internal sealed class SiteStats {
    public SiteSample Last = new SiteSample();
    public List<string> Products = new List<string>();
    public double Utilization;
    public double Working;
    public double Disabled;
    public double OutputFull;
    public double BurntFull;
    public double Power;
    public double Fuel;
    public double Depleted;
    public Dictionary<string, double> Missing = new Dictionary<string, double>(StringComparer.Ordinal);
    public Dictionary<string, double> Near = new Dictionary<string, double>(StringComparer.Ordinal);
    public Dictionary<string, double> Full = new Dictionary<string, double>(StringComparer.Ordinal);

    /// <summary>Maschinen, die laufen duerften (nicht per Schaltung aus).</summary>
    public double Active => Math.Max(0, Last.Machines - Disabled);
}

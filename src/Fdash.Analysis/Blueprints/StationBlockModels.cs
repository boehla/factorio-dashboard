using System.Text.Json.Serialization;

namespace Fdash.Analysis.Blueprints;

/// <summary>Was der Benutzer am Block aendern kann. Schluessel ist <see cref="BlockStation.Key"/>.</summary>
public sealed class StationBlockOptions {
    /// <summary>Zuege mit in den Blueprint nehmen.</summary>
    public bool Trains { get; init; } = true;
    /// <summary>Station ausdruecklich mitnehmen oder weglassen.</summary>
    public IReadOnlyDictionary<string, bool> Include { get; init; } = new Dictionary<string, bool>();
    /// <summary>Ein anderer Stationsname als der vorgeschlagene.</summary>
    public IReadOnlyDictionary<string, string> Names { get; init; } = new Dictionary<string, string>();
    /// <summary>So viele Maschinen samt Belts und Rohren mit einplanen; 0 = nur die Stationen.</summary>
    public int Machines { get; init; }
    /// <summary>So viele Maschinen einplanen, wie hineinpassen; <see cref="Machines"/> gilt dann nicht.</summary>
    public bool Most { get; init; }
    /// <summary>
    /// Fuers Erste nur so viele Maschinen setzen, 0 = alle. Der Block wird trotzdem fuer alle gerechnet, siehe
    /// <see cref="StationBlockPlan.Starter"/>.
    /// </summary>
    [JsonIgnore]
    public int Initial { get; init; }
    /// <summary>
    /// Nur die Stationen, aber so viele, wie <see cref="Machines"/> Maschinen brauchen. Den Rest baut der Benutzer selbst.
    /// </summary>
    public bool StationsOnly { get; init; }
    /// <summary>Groesse des Blocks in Zellen. Gleise zwischen den Zellen gibt es dann keine.</summary>
    public int CellsWide { get; init; } = 1;
    public int CellsHigh { get; init; } = 1;
    /// <summary>Gebaeude fuer das Rezept, null = Vorauswahl.</summary>
    public string? Building { get; init; }
    /// <summary>
    /// Die ganze Kette ab diesem Rohstoff bauen statt nur das eine Rezept, siehe <see cref="StationBlockPlan.ChainRaws"/>.
    /// Dann zaehlen <see cref="ChainPerMin"/> und <see cref="Most"/>, nicht <see cref="Machines"/>.
    /// </summary>
    public string? ChainFrom { get; init; }
    /// <summary>So viel soll die Kette je Minute liefern.</summary>
    public double ChainPerMin { get; init; }
    /// <summary>Ware -&gt; <see cref="ByproductModes"/>.</summary>
    public IReadOnlyDictionary<string, string> Byproducts { get; init; } = new Dictionary<string, string>();
    /// <summary>Zutat -&gt; <see cref="IngredientSources"/>; ohne Angabe entscheidet <see cref="Include"/>.</summary>
    public IReadOnlyDictionary<string, string> Sources { get; init; } = new Dictionary<string, string>();
    /// <summary>Zuege je Haltestelle, 1 bis <see cref="BlockStation.MostTrains"/>; das Zuglimit ist gleich hoch.</summary>
    public IReadOnlyDictionary<string, int> TrainCounts { get; init; } = new Dictionary<string, int>();
    /// <summary>Was der Benutzer bei frueheren Blueprints gewaehlt hat. Es gilt, wo diese Anfrage nichts sagt.</summary>
    public IReadOnlyDictionary<string, WareChoice> Remembered { get; set; } = new Dictionary<string, WareChoice>();
    /// <summary>Gilt fuer alle Blueprints, deshalb kommt es nicht aus der Anfrage, sondern aus den Einstellungen.</summary>
    public LocomotiveFuel Fuel { get; set; } = new LocomotiveFuel(null, LocomotiveFuel.Standard);
}

/// <summary>Die letzte Auswahl bei einer Ware; null = dazu wurde noch nichts gewaehlt.</summary>
/// <param name="Include">Station mitnehmen, wenn der Block keine Maschinen bekommt.</param>
/// <param name="Station">Stationsname.</param>
/// <param name="Source">Einer aus <see cref="IngredientSources"/>.</param>
/// <param name="Byproduct">Einer aus <see cref="ByproductModes"/>.</param>
/// <param name="Trains">Zuege je Haltestelle.</param>
public sealed record WareChoice(bool? Include = null, string? Station = null, string? Source = null, string? Byproduct = null,
    int? Trains = null);

/// <summary>Womit eine neue Lok losfaehrt.</summary>
/// <param name="Item">Null = womit die Loks dieser Ware schon fahren.</param>
public sealed record LocomotiveFuel(string? Item, int Count) {
    public const int Standard = 50;
}

/// <summary>Ein Stationsname, der fuer die Ware in Frage kommt, und wie viele Zuege ihn anfahren.</summary>
public sealed record StationChoice(string Name, int Trains);

public sealed class BlockStation {
    public const string Deliver = "deliver";
    public const string Request = "request";

    public string Key => Role + ":" + Item;
    public string Item { get; init; } = "";
    public string Type { get; init; } = "item";
    /// <summary>deliver = Produkt geht ins Zugnetz, request = Zutat kommt in den Block.</summary>
    public string Role { get; init; } = Request;
    /// <summary>So warm muss das Fluid laut Rezept mindestens sein, und waermer darf es nicht sein. Bei einem
    /// Produkt steht in beiden, wie warm es herauskommt.</summary>
    public double? MinTemperature { get; init; }
    public double? MaxTemperature { get; init; }
    public string Station { get; set; } = "";
    public List<StationChoice> Choices { get; set; } = new List<StationChoice>();
    public bool Included { get; set; }
    /// <summary>Haltestellen im Block; mehr als eine, wenn ein Belt oder ein Bahnsteig nicht reicht.</summary>
    public int Stops { get; set; } = 1;
    /// <summary>Menge je Minute, wenn der Block nur Stationen bekommt und die Zahl der Maschinen bekannt ist.</summary>
    public double? PerMin { get; set; }
    public bool Train { get; set; }
    /// <summary>Zuglimit jeder Haltestelle; so viele Zuege bringt sie auch mit, wenn <see cref="Train"/> gilt.</summary>
    public int TrainsPerStop { get; set; } = 1;
    /// <summary>Hinter dem Zug an der Abnahme ist Platz fuer einen zweiten, wenn er nicht laenger als Lok und Waggon ist.</summary>
    public int MostTrains { get; set; } = 1;
    /// <summary>Entsteht laut Markierung immer vor Ort und braucht deshalb keine Station.</summary>
    public bool OnSite { get; set; }
    /// <summary>Warum kein Zug dabei ist: delivery | no_supplier | long_train.</summary>
    public string? NoTrain { get; set; }
}

public sealed class StationBlockPlan {
    public string Recipe { get; init; } = "";
    public string Label { get; init; } = "";
    public List<BlockStation> Stations { get; init; } = new List<BlockStation>();
    /// <summary>False: ohne Zuggruppen sind die Stationsnamen nur nach Schema geraten.</summary>
    public bool TrainDataKnown { get; init; }
    /// <summary>no_stations | too_many_stations | no_layout, dann gibt es keinen Blueprint.</summary>
    public string? Error { get; set; }
    /// <summary>Der Versuch, die Maschinen zu setzen; null, wenn nur Stationen gefragt waren.</summary>
    public BlockProduction? Production { get; set; }
    /// <summary>Rohstoffe, aus denen ein Block die Ware ueber mehrere Rezepte selbst machen kann, der ergiebigste zuerst.</summary>
    public IReadOnlyList<string> ChainRaws { get; set; } = new List<string>();
    public int MaxStations { get; init; }
    /// <summary>Fuer welches Gebaeude die Stationen gezaehlt sind, wenn der Block nur Stationen bekommt.</summary>
    public string? Building { get; init; }
    public IReadOnlyList<BuildingChoice> Buildings { get; init; } = new List<BuildingChoice>();
    public int Trains { get; set; }
    public int Entities { get; set; }
    public string? Blueprint { get; set; }
    /// <summary>
    /// Derselbe Block mit weniger Maschinen (<see cref="StationBlockOptions.Initial"/>), alles andere steht schon an seinem Platz.
    /// </summary>
    public StationBlockPlan? Starter { get; private set; }
    /// <summary>
    /// Der ganze Block zum Darueberlegen auf den <see cref="Starter"/>. Ohne Zuege: Die ersten sind da laengst unterwegs, der
    /// Blueprint braechte sonst noch einmal welche.
    /// </summary>
    public string? Expansion { get; private set; }
    /// <summary>Baut Teilausbau und Erweiterung aus derselben Loesung; null, wenn es keine Maschinen gibt.</summary>
    [JsonIgnore]
    internal Func<int, (StationBlockPlan Starter, string Expansion)>? Split { get; init; }
    /// <summary>Kennung des fertigen Strings: Daran erkennt die Oberflaeche, ob ein Testlauf zu genau diesem Block gehoert.</summary>
    public string? BlueprintId => Blueprint == null ? null
        : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Blueprint)))[..16];

    /// <summary>Derselbe Plan, dazu der Teilausbau mit so vielen Maschinen. Gerechnet wird dafuer nichts neu.</summary>
    /// <param name="machines">0 oder mindestens so viele, wie der Block hat: kein Teilausbau.</param>
    public StationBlockPlan WithStarter(int machines) {
        StationBlockPlan plan = (StationBlockPlan)MemberwiseClone();
        (plan.Starter, plan.Expansion) = Split != null && machines > 0 && machines < Production!.Machines ? Split(machines) : (null, null);
        return plan;
    }
}

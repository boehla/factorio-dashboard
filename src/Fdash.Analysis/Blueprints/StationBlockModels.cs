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
    /// <summary>Groesse des Blocks in Zellen. Gleise zwischen den Zellen gibt es dann keine.</summary>
    public int CellsWide { get; init; } = 1;
    public int CellsHigh { get; init; } = 1;
    /// <summary>Gebaeude fuer das Rezept, null = Vorauswahl.</summary>
    public string? Building { get; init; }
    /// <summary>Ware -&gt; <see cref="ByproductModes"/>.</summary>
    public IReadOnlyDictionary<string, string> Byproducts { get; init; } = new Dictionary<string, string>();
    /// <summary>Zutat -&gt; <see cref="IngredientSources"/>; ohne Angabe entscheidet <see cref="Include"/>.</summary>
    public IReadOnlyDictionary<string, string> Sources { get; init; } = new Dictionary<string, string>();
    /// <summary>Gilt fuer alle Blueprints, deshalb kommt es nicht aus der Anfrage, sondern aus den Einstellungen.</summary>
    public LocomotiveFuel Fuel { get; set; } = new LocomotiveFuel(null, LocomotiveFuel.Standard);
}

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
    public bool Train { get; set; }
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
    public int MaxStations { get; init; }
    public int Trains { get; set; }
    public int Entities { get; set; }
    public string? Blueprint { get; set; }
    /// <summary>Kennung des fertigen Strings: Daran erkennt die Oberflaeche, ob ein Testlauf zu genau diesem Block gehoert.</summary>
    public string? BlueprintId => Blueprint == null ? null
        : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Blueprint)))[..16];
}

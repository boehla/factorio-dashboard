namespace Fdash.Analysis.Blueprints;

/// <summary>Was der Benutzer am Block aendern kann. Schluessel ist <see cref="BlockStation.Key"/>.</summary>
public sealed class StationBlockOptions {
    /// <summary>Zuege mit in den Blueprint nehmen.</summary>
    public bool Trains { get; init; } = true;
    /// <summary>Station ausdruecklich mitnehmen oder weglassen.</summary>
    public IReadOnlyDictionary<string, bool> Include { get; init; } = new Dictionary<string, bool>();
    /// <summary>Ein anderer Stationsname als der vorgeschlagene.</summary>
    public IReadOnlyDictionary<string, string> Names { get; init; } = new Dictionary<string, string>();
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
    public string Station { get; set; } = "";
    public List<StationChoice> Choices { get; set; } = new List<StationChoice>();
    public bool Included { get; set; }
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
    /// <summary>no_stations | too_many_stations, dann gibt es keinen Blueprint.</summary>
    public string? Error { get; set; }
    public int MaxStations { get; init; }
    public int Trains { get; set; }
    public int Entities { get; set; }
    public string? Blueprint { get; set; }
}

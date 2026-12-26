using Fdash.Core;

namespace Fdash.Analysis;

/// <summary>Eine Zutat im Plan-Baum. Wird so gespeichert und so ans Frontend geschickt.</summary>
public sealed class SupplyNode {
    public int? Id { get; set; }
    public string ItemName { get; set; } = "";
    public string ItemType { get; set; } = "item";
    public double AmountPerCraft { get; set; }
    /// <summary>"local" | "train" | "ignore". Nur ignore hat eine Wirkung: ob ein
    /// Item am Zug haengt, wird live geprueft und nicht gespeichert.</summary>
    public string Source { get; set; } = "local";
    public string? ChildRecipe { get; set; }
    /// <summary>Woher das Rezept kommt, siehe <see cref="SupplyOrigin"/>.</summary>
    public string Origin { get; set; } = SupplyOrigin.manual;
    public List<SupplyNode> Children { get; set; } = new List<SupplyNode>();
    /// <summary>Live berechnet, nie gespeichert.</summary>
    public SupplyNodeState? State { get; set; }
}

public static class SupplyOrigin {
    /// <summary>Vom Benutzer gewaehlt. Gilt auch fuer alle Verweise auf das Item.</summary>
    public const string manual = "manual";
    /// <summary>Vom Zerlegen-Button gesetzt, wird beim naechsten Zerlegen neu berechnet.</summary>
    public const string auto = "auto";
    /// <summary>Bewusst abweichendes Rezept nur an dieser Stelle.</summary>
    public const string detached = "detached";
}

public sealed class SupplyNodeState {
    /// <summary>train | onsite | running | ignored | ref | ready | waiting | research | mine | open</summary>
    public string Status { get; set; } = "";
    /// <summary>Bei ref: Pfad der Stelle, an der das Item zerlegt ist ("0.3.1", leer = Wurzel).</summary>
    public string? RefPath { get; set; }
    /// <summary>Das Item steckt in seiner eigenen Kette und braucht eine Startmenge.</summary>
    public bool Cycle { get; set; }
    /// <summary>Nicht Teil des Rezepts darueber, sondern von Hand ergaenzt.</summary>
    public bool Added { get; set; }
    public int Stations { get; set; }
    public int Machines { get; set; }
    public string? Tier { get; set; }
    public List<string> Missing { get; set; } = new List<string>();
    public List<string> Techs { get; set; } = new List<string>();
    public double? RequiredPerMin { get; set; }
    /// <summary>Bei open: warum es kein Rezept gibt, wie <see cref="BuildEntry.Reason"/>.</summary>
    public string? Reason { get; set; }
    public string? Note { get; set; }
}

public sealed class SupplyPlanChain {
    public int Id { get; init; }
    public string TargetItem { get; init; } = "";
    public string RecipeName { get; init; } = "";
    public double? TargetPerMin { get; init; }
    public List<SupplyNode> Nodes { get; init; } = new List<SupplyNode>();
}

public sealed record TrainWare(string Type, int Stations);

/// <summary>Alles, was der Planer ueber die Fabrik wissen muss — als ein Stand, damit
/// eine Berechnung nicht mittendrin einen neueren Snapshot sieht.</summary>
public sealed class SupplyWorld {
    public required RecipeIndex Index { get; init; }
    public required RecipeAvailability Availability { get; init; }
    public IReadOnlyDictionary<string, TrainWare> Provides { get; init; } = new Dictionary<string, TrainWare>();
    public IReadOnlyDictionary<string, TrainWare> Requests { get; init; } = new Dictionary<string, TrainWare>();
    public IReadOnlySet<string> OnSite { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> Later { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> Dismissed { get; init; } = new HashSet<string>();
    public Func<string, int> MachinesOf { get; init; } = _ => 0;
    public Func<string, ItemState> State { get; init; } = _ => new ItemState(0, 0, 0, 0);
    /// <summary>Abbaubares Item -&gt; Bohrer, die es auf dieser Oberflaeche foerdern.
    /// Nur was dort wirklich als Feld liegt.</summary>
    public IReadOnlyDictionary<string, int> Mineable { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, string> BurntFrom { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<CrafterProto> Crafters { get; init; } = new List<CrafterProto>();
}

public sealed record MachineEstimate {
    public string? Building { get; init; }
    public double Count { get; init; }
    /// <summary>Mit dem gemessenen Tempo laufender Maschinen gerechnet statt mit dem Grundtempo.</summary>
    public bool Measured { get; init; }
    /// <summary>Gebaeude, das erst mit Modulen auf Tempo kommt; die Zahl ist deutlich zu hoch.</summary>
    public bool NeedsModules { get; init; }
}

public sealed class BuildVariant {
    public string Recipe { get; init; } = "";
    public string Status { get; set; } = "";
    public string Tier { get; set; } = "";
    public bool Standard { get; set; }
    public List<string> Missing { get; set; } = new List<string>();
    /// <summary>Zutaten, die nur lokal laufen und noch keine Zugstation haben.</summary>
    public List<string> LocalOnly { get; set; } = new List<string>();
    /// <summary>Zutaten, fuer die es dieses Item selbst schon braucht.</summary>
    public List<string> Cycle { get; set; } = new List<string>();
    public List<string> Techs { get; set; } = new List<string>();
    public List<RecipeIo> Ingredients { get; set; } = new List<RecipeIo>();
    public List<int> Chains { get; set; } = new List<int>();
    public int Places { get; set; }
    public double? RequiredPerMin { get; set; }
    public MachineEstimate? Machines { get; set; }
}

public sealed class BuildEntry {
    public string Item { get; init; } = "";
    public string Type { get; set; } = "item";
    /// <summary>ready | waiting | research | open</summary>
    public string Section { get; set; } = "";
    /// <summary>Nur ohne Rezept: mine | burnt | unplanned | unreachable | no_recipe.</summary>
    public string? Reason { get; set; }
    public string? Note { get; set; }
    /// <summary>1 = alle Zutaten vorhanden, sonst eins mehr als die hoechste offene Zutat.</summary>
    public int Level { get; set; }
    /// <summary>Wie viele andere offene Items direkt oder indirekt darauf warten.</summary>
    public int Unlocks { get; set; }
    public bool Later { get; set; }
    /// <summary>Zugstationen, die es schon anfordern.</summary>
    public int RequestStations { get; set; }
    public double? RequiredPerMin { get; set; }
    public List<int> Chains { get; set; } = new List<int>();
    public List<BuildVariant> Variants { get; set; } = new List<BuildVariant>();
}

/// <summary>Ein vorhandenes Item, von dem die Chains etwas brauchen.</summary>
public sealed class SupplyDemand {
    public string Item { get; init; } = "";
    public string Type { get; set; } = "item";
    /// <summary>train | onsite | running</summary>
    public string Supply { get; set; } = "";
    public int Stations { get; set; }
    public int Machines { get; set; }
    public int RequestStations { get; set; }
    /// <summary>Es gibt eine Lieferstation, aber keine Maschine, keinen Bohrer und keine Produktion.</summary>
    public bool NoSource { get; set; }
    public double? RequiredPerMin { get; set; }
    public double ProducedPerMin { get; set; }
    public double ConsumedPerMin { get; set; }
    public List<int> Chains { get; set; } = new List<int>();
}

public sealed class RequestedItem {
    public string Item { get; init; } = "";
    public string Type { get; init; } = "item";
    public int Stations { get; init; }
    public int Machines { get; init; }
    public bool Later { get; init; }
    /// <summary>Kommt in einer der ausgewerteten Chains vor.</summary>
    public bool Planned { get; set; }
}

public sealed record OnSiteSuggestion(string Item, int Machines);

public sealed class ChainSummary {
    public int Id { get; init; }
    /// <summary>open | train | onsite | running — wie es um das Ziel selbst steht.</summary>
    public string Status { get; set; } = "open";
    public int Ready { get; set; }
    public int Waiting { get; set; }
    public int Research { get; set; }
    public int Open { get; set; }
}

public sealed class BuildListResult {
    public List<BuildEntry> Entries { get; init; } = new List<BuildEntry>();
    public List<SupplyDemand> Supplies { get; init; } = new List<SupplyDemand>();
    public List<RequestedItem> Requested { get; init; } = new List<RequestedItem>();
    public List<ChainSummary> Chains { get; init; } = new List<ChainSummary>();
    public List<string> OnSite { get; init; } = new List<string>();
    public List<OnSiteSuggestion> Suggestions { get; init; } = new List<OnSiteSuggestion>();
    /// <summary>Jobs des Mods, die fuer diese Oberflaeche noch nichts geliefert haben.
    /// Ohne sie sieht z. B. ein vorhandenes Erzfeld wie ein fehlendes aus.</summary>
    public List<string> MissingData { get; set; } = new List<string>();
    /// <summary>False: der Mod meldet die Freischaltung nicht, sie ist hergeleitet.</summary>
    public bool ExactAvailability { get; init; }
}

public sealed class BreakdownResult {
    public string RecipeName { get; set; } = "";
    /// <summary>Items, fuer die der Button ein Rezept eingetragen hat.</summary>
    public int Planned { get; set; }
    /// <summary>Items ohne erreichbares Rezept — auch Rohstoffe, die abgebaut werden.</summary>
    public List<string> Unresolved { get; set; } = new List<string>();
}

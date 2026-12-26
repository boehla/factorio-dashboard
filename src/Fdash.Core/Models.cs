namespace Fdash.Core;

// Datenmodelle pro Modul (Plan §3). Bewusst schlank gehalten; die Aggregation
// passiert in Lua, C# deserialisiert nur. Fuer generische/modded Items werden
// Dictionaries statt fester Felder verwendet.

// --- Assembler / Maschinen (§3.1) ---
public sealed record MachineRecipeStat {
    public int Total { get; init; }
    public Dictionary<string, int> Status { get; init; } = new();
    public double AvgSpeed { get; init; }
    public bool Modded { get; init; }
}

public sealed record AssemblersSnapshot {
    public string Surface { get; init; } = "";
    public Dictionary<string, MachineRecipeStat> ByRecipe { get; init; } = new();
    public int NoRecipe { get; init; }
}

// --- Zuege (§3.2) ---
public sealed record TrainProblem {
    public int Id { get; init; }
    public string? Surface { get; init; }
    public string State { get; init; } = "";
    public string? ScheduleStation { get; init; }
}

public sealed record TrainsSnapshot {
    public List<TrainProblem> Problems { get; init; } = new();
    public TrainTotals Totals { get; init; } = new();
}

public sealed record TrainTotals {
    public int Total { get; init; }
    public int Ok { get; init; }
    public int Problem { get; init; }
}

// --- Strom (§3.3) ---
public sealed record PowerNetwork {
    public int Id { get; init; }
    public double Production { get; init; }
    public double Consumption { get; init; }
    public double Satisfaction { get; init; }
    public Dictionary<string, double> ByProducer { get; init; } = new();
    public Dictionary<string, double> ByConsumerGroup { get; init; } = new();
}

public sealed record PowerSnapshot {
    public string Surface { get; init; } = "";
    public List<PowerNetwork> Networks { get; init; } = new();
}

// --- Logistik (§3.5) ---
public sealed record RobotStat {
    public int Total { get; init; }
    public int Idle { get; init; }
    public int Working { get; init; }
    public int Charging { get; init; }
    public int WaitingForCharge { get; init; }
}

public sealed record LogisticNetwork {
    public int Id { get; init; }
    public int Roboports { get; init; }
    public RobotStat LogisticRobots { get; init; } = new();
    public RobotStat ConstructionRobots { get; init; } = new();
}

public sealed record LogisticsSnapshot {
    public string Surface { get; init; } = "";
    public List<LogisticNetwork> Networks { get; init; } = new();
}

// --- Ressourcen (§3.4) ---
public sealed record ResourceStat {
    public bool Infinite { get; init; }
    public double? TotalAmount { get; init; }
    public double? CoveredAmount { get; init; }
    public int DrillsTotal { get; init; }
    public int DrillsWorking { get; init; }
    public double RateCurrent { get; init; }
    public double RateMax { get; init; }
    public double? DepletionSeconds { get; init; }
    public double? YieldPct { get; init; }
}

public sealed record ResourcesSnapshot {
    public string Surface { get; init; } = "";
    public Dictionary<string, ResourceStat> Resources { get; init; } = new();
    // Fortschritt des chunked Scans fuer die UI (§7)
    public int ScanStep { get; init; }
    public int ScanTotal { get; init; }
    public long LastCompleteTs { get; init; }
}

// --- Rezept-Prototypen (Item-Abhaengigkeitsgraph) ---
public sealed record RecipeIo {
    public string Name { get; init; } = "";
    public string Type { get; init; } = "item";   // "item" | "fluid"
    public double Amount { get; init; } = 1;      // expected items/fluid per craft (amount * probability)

    // Ab hier Mod 0.6.0 und nur gesetzt, wenn der Prototyp etwas vorgibt.

    /// <summary>Feste Fluidbox, 1-basiert, Ein- und Ausgaenge getrennt gezaehlt.
    /// Wie daraus Anschluesse werden, weiss <c>FluidPorts</c>.</summary>
    public int? FluidBoxIndex { get; init; }
    /// <summary>Weitere Fluidboxen fuer dasselbe Fluid, nur zusammen mit <see cref="FluidBoxIndex"/>.</summary>
    public List<int>? ExtraFluidBoxes { get; init; }
    /// <summary>Zutat: so warm muss das Fluid mindestens sein.</summary>
    public double? MinTemperature { get; init; }
    /// <summary>Zutat: waermer darf das Fluid nicht sein.</summary>
    public double? MaxTemperature { get; init; }
    /// <summary>Produkt: Temperatur, mit der es herauskommt; null = Standardtemperatur des Fluids.</summary>
    public double? Temperature { get; init; }
    /// <summary>Produkt: Menge je Durchlauf, die Produktivitaet nicht vermehrt (Katalysator).</summary>
    public double? IgnoredByProductivity { get; init; }
}

public sealed record RecipeProto {
    public string Name { get; init; } = "";
    public double EnergyRequired { get; init; } = 0.5;  // crafting time in seconds @ speed 1
    public string? Category { get; init; }
    /// <summary>Alle Kategorien (seit Factorio 2.1 koennen es mehrere sein); die erste ist <see cref="Category"/>.</summary>
    public List<string> Categories { get; init; } = new();
    /// <summary>Hauptprodukt laut Prototyp, null wenn das Rezept keines benennt.</summary>
    public string? MainProduct { get; init; }
    /// <summary>Im Spiel versteckt: Recycling, Entsorgung und Aehnliches.</summary>
    public bool Hidden { get; init; }
    /// <summary>Ob Produktivitaetsmodule erlaubt sind — bei einer zu langsamen Stufe die erste Frage.</summary>
    public bool AllowProductivity { get; init; }
    /// <summary>Modularten, die eine Maschine mit diesem Rezept annimmt (Mod 0.6.0); null = alle, die das Gebaeude nimmt.</summary>
    public List<string>? ModuleCategories { get; init; }
    public List<RecipeIo> Ingredients { get; init; } = new();
    public List<RecipeIo> Products { get; init; } = new();
}

/// <summary>
/// Ein Gebaeude, das Rezepte ausfuehrt (Mod 0.4.0). Damit laesst sich fuer ein
/// Item, das noch niemand baut, wenigstens ungefaehr sagen, wie viele Maschinen
/// es braucht.
/// </summary>
public sealed record CrafterProto {
    public string Name { get; init; } = "";
    public List<string> Categories { get; init; } = new();
    /// <summary>Grundtempo ohne Module.</summary>
    public double Speed { get; init; } = 1;
    public int ModuleSlots { get; init; }
    /// <summary>Eingebauter Tempobonus in Prozent, zaehlt wie ein Modul. Pyanodons Tier- und Pflanzengebaeude haben -100.</summary>
    public double BaseSpeed { get; init; }
    /// <summary>Eingebauter Produktivitaetsbonus in Prozent.</summary>
    public double BaseProductivity { get; init; }
    /// <summary>Item, mit dem es gebaut wird — null heisst: nicht baubar.</summary>
    public string? Item { get; init; }

    // --- Ab hier Mod 0.6.0: was ein Blueprint ueber das Gebaeude wissen muss.

    /// <summary>Prototyp-Typ: assembling-machine, furnace oder rocket-silo. Einem
    /// Ofen laesst sich kein Rezept vorgeben, er richtet sich nach der Zutat.</summary>
    public string Type { get; init; } = "assembling-machine";
    public bool Hidden { get; init; }
    /// <summary>Grundflaeche in Tiles fuer Richtung Nord. 0 = unbekannt (Export vor 0.6.0).</summary>
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Rotatable { get; init; } = true;
    /// <summary>Laesst sich spiegeln (Blueprint-Feld <c>mirror</c>).</summary>
    public bool Mirrorable { get; init; } = true;
    /// <summary>null an Land, "water" nur auf Wasser, "any" ueberall, "rules" mit Sonderregeln.</summary>
    public string? Ground { get; init; }
    public EnergyProto Energy { get; init; } = new();
    /// <summary>Alle Fluidboxen in Spielreihenfolge, die der Energiequelle zuletzt.</summary>
    public List<FluidBoxProto> FluidBoxes { get; init; } = new();
    /// <summary>Ohne Rezept sind alle Fluidboxen da und verbinden sich mit Rohren daneben.
    /// Mit Rezept gibt es wie bei jedem Gebaeude nur die, die es belegt.</summary>
    public bool FluidBoxesAlwaysOn { get; init; }
    /// <summary>Punkt fuer Richtung Nord, an dem das Gebaeude sein Erzeugnis selbst ablegt; null = Inserter noetig.</summary>
    public TileOffset? OutputAt { get; init; }
    /// <summary>Einziges Rezept, das das Gebaeude ausfuehrt.</summary>
    public string? FixedRecipe { get; init; }
    /// <summary>Hoechstzahl an Item-Zutaten bzw. Item-Produkten, null = keine Grenze.</summary>
    public int? MaxItemIngredients { get; init; }
    public int? MaxItemProducts { get; init; }
    /// <summary>Erlaubte Modul-Effekte (speed, productivity, consumption, pollution, quality).</summary>
    public List<string> ModuleEffects { get; init; } = new();
    /// <summary>Erlaubte Modulkategorien, null = keine Einschraenkung.</summary>
    public List<string>? ModuleCategories { get; init; }
    public List<SurfaceConditionProto> SurfaceConditions { get; init; } = new();
}

/// <summary>Versatz in Tiles gegen die Gebaeudemitte; x nach Osten, y nach Sueden.</summary>
public sealed record TileOffset(double X, double Y);

/// <summary>Woher ein Gebaeude seine Energie nimmt.</summary>
public sealed record EnergyProto {
    /// <summary>electric | burner | fluid | heat | void (braucht nichts).</summary>
    public string Type { get; init; } = "electric";
    /// <summary>Verbrauch bei Volllast in W.</summary>
    public double UsageW { get; init; }
    /// <summary>Grundlast in W, faellt auch im Leerlauf an (nur Strom).</summary>
    public double DrainW { get; init; }
    public double Effectivity { get; init; } = 1;
    /// <summary>Brennstoffkategorien eines Verbrenners.</summary>
    public List<string> FuelCategories { get; init; } = new();
    /// <summary>Das Fluid wird verbrannt; sonst zaehlt nur seine Waerme.</summary>
    public bool BurnsFluid { get; init; }
    /// <summary>Fluid-Verbrauch in Einheiten/s, soweit fest vorgegeben.</summary>
    public double FluidPerSecond { get; init; }
    /// <summary>Ab dieser Temperatur arbeitet ein waermebetriebenes Gebaeude.</summary>
    public double? HeatMinTemperature { get; init; }
    public List<FluidConnectionProto> HeatConnections { get; init; } = new();
}

/// <summary>Eine Fluidbox laut Prototyp.</summary>
public sealed record FluidBoxProto {
    public const string Input = "input";
    public const string Output = "output";
    public const string Both = "input-output";
    public const string None = "none";

    /// <summary>input | output | input-output | none (Rohre, Tanks, Ventile).</summary>
    public string Kind { get; init; } = None;
    /// <summary>Gehoert zur Energiequelle, nicht zum Rezept.</summary>
    public bool Energy { get; init; }
    /// <summary>Einziges erlaubtes Fluid. Fuer die Rezept-Boxen gibt das Rezept das Fluid vor.</summary>
    public string? Filter { get; init; }
    public double Volume { get; init; }
    public double? MinTemperature { get; init; }
    public double? MaxTemperature { get; init; }
    /// <summary>Anschlusskategorien; zwei Anschluesse passen, wenn sie eine gemeinsam haben ("default" = normales Rohr).</summary>
    public List<string> Categories { get; init; } = new();
    public List<FluidConnectionProto> Connections { get; init; } = new();
}

/// <summary>
/// Ein Anschluss fuer Richtung Nord. X/Y ist die Mitte des Randtiles im Gebaeude,
/// relativ zur Gebaeudemitte; das Rohr liegt ein Tile weiter in <see cref="Direction"/>.
/// Eine Vierteldrehung im Uhrzeigersinn macht daraus (-Y, X) und Direction + 4.
/// </summary>
public sealed record FluidConnectionProto {
    public double X { get; init; }
    public double Y { get; init; }
    /// <summary>0 Nord, 4 Ost, 8 Sued, 12 West — vom Gebaeude weg.</summary>
    public int Direction { get; init; }
    /// <summary>input | output | input-output, aus Sicht des Gebaeudes.</summary>
    public string Flow { get; init; } = FluidBoxProto.Both;
    /// <summary>Unterirdischer Anschluss: groesster Abstand zum Gegenstueck. 0 = normaler Anschluss.</summary>
    public int UndergroundDistance { get; init; }
    /// <summary>Verbindet sich nur per Skript, nie mit einem Rohr daneben.</summary>
    public bool Linked { get; init; }
}

/// <summary>Oberflaechen-Eigenschaft (Druck, Schwerkraft), die im Bereich liegen muss.</summary>
public sealed record SurfaceConditionProto(string Property, double? Min, double? Max);

/// <summary>
/// Ein Logistik-Teil (Mod 0.6.0): Inserter, Belt, Untergrund, Splitter, Rohr, Tank,
/// Pumpe, Ventil, Strommast, Kiste. Felder, die der Typ nicht kennt, bleiben leer.
/// </summary>
public sealed record LogisticProto {
    public string Name { get; init; } = "";
    /// <summary>Prototyp-Typ, z. B. inserter, transport-belt, pipe-to-ground, valve.</summary>
    public string Type { get; init; } = "";
    /// <summary>Item, das es setzt.</summary>
    public string Item { get; init; } = "";
    public bool Hidden { get; init; }
    public int Width { get; init; } = 1;
    public int Height { get; init; } = 1;
    public EnergyProto Energy { get; init; } = new();
    public List<FluidBoxProto> FluidBoxes { get; init; } = new();

    /// <summary>Belt, Splitter, Untergrund: Items/s auf beiden Spuren zusammen.</summary>
    public double ItemsPerSecond { get; init; }
    /// <summary>Belt: zugehoeriger Untergrund und Splitter.</summary>
    public string? Underground { get; init; }
    public string? Splitter { get; init; }
    /// <summary>Untergrund (Belt und Rohr): groesster Abstand der beiden Enden, dazwischen liegt ein Tile weniger.</summary>
    public int MaxDistance { get; init; }

    /// <summary>Inserter: Umdrehungen je Tick.</summary>
    public double RotationSpeed { get; init; }
    /// <summary>Inserter: Tiles je Tick.</summary>
    public double ExtensionSpeed { get; init; }
    /// <summary>Inserter, Richtung Nord: greift hier (Norden) und legt dort (Sueden) ab.</summary>
    public TileOffset? Pickup { get; init; }
    public TileOffset? Drop { get; init; }
    public int FilterSlots { get; init; }
    public bool Bulk { get; init; }
    /// <summary>Inserter: Zuschlag des Prototyps auf die Handgroesse.</summary>
    public int StackBonus { get; init; }
    /// <summary>Inserter: Stapelhoehe, die er auf einen Belt legt.</summary>
    public int BeltStack { get; init; } = 1;

    /// <summary>Rohr, Tank: Inhalt in Einheiten.</summary>
    public double Capacity { get; init; }
    /// <summary>Pumpe, Ventil: Einheiten/s.</summary>
    public double FluidPerSecond { get; init; }
    /// <summary>Ventil: one-way | overflow | top-up. Logistikkiste: requester, passive-provider usw.</summary>
    public string? Mode { get; init; }
    /// <summary>Ventil: Fuellstand 0..1, ab dem (overflow) bzw. bis zu dem (top-up) es oeffnet.</summary>
    public double Threshold { get; init; }

    /// <summary>Strommast: Versorgungsradius ab Mitte und Leitungslaenge.</summary>
    public double SupplyRadius { get; init; }
    public double WireDistance { get; init; }
    /// <summary>Kiste: Plaetze.</summary>
    public int Slots { get; init; }
}

/// <summary>Ein Modul; Effekte in Prozent (speed, productivity, consumption, pollution, quality).</summary>
public sealed record ModuleProto {
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public int Tier { get; init; }
    public Dictionary<string, double> Effects { get; init; } = new();
}

/// <summary>Was ein Planer ueber ein Item wissen muss (Mod 0.6.0).</summary>
public sealed record ItemProto {
    public string Name { get; init; } = "";
    /// <summary>0 = unbekannt (Export vor 0.6.0).</summary>
    public int StackSize { get; init; }
    /// <summary>Brennwert in J, 0 = kein Brennstoff.</summary>
    public double FuelValue { get; init; }
    public List<string> FuelCategories { get; init; } = new();
    /// <summary>Was beim Verbrennen uebrig bleibt, meist Asche; null = nichts.</summary>
    public string? Burnt { get; init; }
}

/// <summary>Fluid-Eigenschaften (Mod 0.6.0).</summary>
public sealed record FluidProto {
    public string Name { get; init; } = "";
    /// <summary>Brennwert in J je Einheit, 0 = brennt nicht.</summary>
    public double FuelValue { get; init; }
    public double DefaultTemperature { get; init; } = 15;
}

/// <summary>
/// Eine Technologie aus dem Prototyp-Export (Mod 0.2.0). Statisch pro Save,
/// deshalb einmalig geladen — anders als der Laufzeit-Job research_state, der
/// nur sagt, was gerade forschbar ist.
/// </summary>
public sealed record TechProto {
    public string Name { get; init; } = "";
    public List<string> Prerequisites { get; init; } = new();
    public List<string> UnlockedRecipes { get; init; } = new();
    public double UnitCount { get; init; }
    public double UnitEnergy { get; init; }
    public List<RecipeIo> Packs { get; init; } = new();
    public int? MaxLevel { get; init; }
    public bool Upgrade { get; init; }
}

// --- Produktion / Stall (§3.8) ---
public sealed record ProductionItem {
    public string Item { get; init; } = "";
    public double ProducedPerMin { get; init; }
    public double ConsumedPerMin { get; init; }
    public double Ratio { get; init; }
    public string Trend { get; init; } = "flat";
}

public sealed record StallItem {
    public string Item { get; init; } = "";
    public string Reason { get; init; } = "";
    public int MachinesAffected { get; init; }
    public int SinceSeconds { get; init; }
}

public sealed record ProductionSnapshot {
    public string Surface { get; init; } = "";
    public List<ProductionItem> Items { get; init; } = new();
    public List<StallItem> Stalled { get; init; } = new();
}

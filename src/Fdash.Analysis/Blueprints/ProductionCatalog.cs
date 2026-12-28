using System.Text.Json.Nodes;
using Fdash.Analysis.Blueprints.Layout;
using Fdash.Core;

namespace Fdash.Analysis.Blueprints;

/// <summary>Ein Gebaeude, das ein Rezept ausfuehrt, und wie schnell es das tut.</summary>
public sealed class BuildingChoice {
    public string Name { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>Schon herstellbar; sonst steht im Blueprint etwas, das noch niemand bauen kann.</summary>
    public bool Buildable { get; init; }
    /// <summary>Durchlaeufe je Minute und Maschine, Module eingerechnet.</summary>
    public double CraftsPerMin { get; init; }
    /// <summary>Tempo mit Modulen, 1 = Rezeptzeit.</summary>
    public double Speed { get; init; }
    /// <summary>Modul, das die Rechnung voraussetzt, null = keins.</summary>
    public string? Module { get; init; }
    public int ModuleCount { get; init; }
    /// <summary>Mehr Ausstoss durch die Module, 0,1 = 10 %.</summary>
    public double Productivity { get; init; }
    /// <summary>electric | burner | fluid | heat | void.</summary>
    public string Energy { get; init; } = "electric";
    /// <summary>Brennstoff, den der Block dafuer zusaetzlich braucht.</summary>
    public string? Fuel { get; init; }
    public string FuelType { get; init; } = "item";
    public double FuelPerMin { get; init; }
    /// <summary>Was der Brennstoff uebrig laesst (Asche). Die Maschine gibt es wie ein Produkt aus.</summary>
    public string? Burnt { get; init; }
    /// <summary>Stromverbrauch einer Maschine unter Volllast.</summary>
    public double PowerW { get; init; }
}

/// <summary>
/// Alles, was der Blueprint-Generator ueber Gebaeude, Module und Logistik wissen muss.
/// </summary>
public sealed class ProductionCatalog {
    // Passen in fast jedes Gebaeude.
    private static readonly HashSet<string> generalModules = new HashSet<string> { "speed", "productivity", "efficiency", "quality" };

    public required IReadOnlyList<CrafterProto> Crafters { get; init; }
    public required IReadOnlyDictionary<string, LogisticProto> Logistics { get; init; }
    public required IReadOnlyDictionary<string, ModuleProto> Modules { get; init; }
    public required IReadOnlyDictionary<string, ItemProto> Items { get; init; }
    public required IReadOnlyDictionary<string, FluidProto> Fluids { get; init; }
    public required IReadOnlyDictionary<string, RecipeProto> Recipes { get; init; }
    /// <summary>Ob sich ein Item mit der bisherigen Forschung herstellen laesst.</summary>
    public required Func<string, bool> CanBuild { get; init; }
    /// <summary>Ob dieses Rezept schon erforscht ist.</summary>
    public Func<string, bool> Unlocked { get; init; } = _ => true;
    /// <summary>Wie viele Haltestellen eine Ware liefern; entscheidet zwischen gleichwertigen Brennstoffen.</summary>
    public Func<string, int> Suppliers { get; init; } = _ => 0;
    /// <summary>Was aus dem Boden kommt.</summary>
    public IReadOnlyCollection<string> Raws { get; init; } = new List<string>();

    /// <summary>False bei einem Export vor Mod 0.6.0: Ohne Gebaeudegroessen laesst sich nichts zeichnen.</summary>
    public bool Ready => Logistics.Count > 0;

    /// <summary>Ob diese Lok das Item verbrennt; ohne Angabe im Export wird es ihr zugetraut.</summary>
    public bool Burns(string locomotive, string item) =>
        !Logistics.TryGetValue(locomotive, out LogisticProto? l) || Items.GetValueOrDefault(item)?.FuelCategories.Any(l.Energy.FuelCategories.Contains) == true;

    /// <summary>Verteilt den Brennstoff auf die Faecher der Lok; was nicht hineinpasst, faellt weg.</summary>
    public List<int> FuelStacks(string locomotive, string item, int count) {
        int stack = Items.GetValueOrDefault(item) is { StackSize: > 0 } known ? known.StackSize : LocomotiveFuel.Standard;
        int slots = Logistics.GetValueOrDefault(locomotive) is { Slots: > 0 } l ? l.Slots : 1;
        List<int> stacks = new List<int>();
        for(int rest = count; rest > 0 && stacks.Count < slots; rest -= stack) stacks.Add(Math.Min(rest, stack));
        return stacks;
    }

    /// <summary>Was eine Pumpe schafft, Einheiten/s.</summary>
    internal double PumpPerSecond => Logistics.GetValueOrDefault("pump") is { FluidPerSecond: > 0 } pump ? pump.FluidPerSecond : 1200;

    /// <summary>Gebaeude fuer ein Rezept, die Vorauswahl zuerst: herstellbar, dann die kleinste Stufe.</summary>
    public List<BuildingChoice> BuildingsFor(RecipeProto recipe) {
        List<BuildingChoice> list = new List<BuildingChoice>();
        HashSet<string> names = Crafters.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        foreach(CrafterProto c in Crafters) {
            // Setzt ein Item mehrere Gebaeude, ist das gleichnamige gemeint. Die anderen sind Varianten, gegen die
            // das Spiel es nach einer Forschung selbst tauscht (Pyanodons "-turd").
            if(c.Item != null && c.Item != c.Name && names.Contains(c.Item)) continue;
            // Eine Zelle liegt auf Land.
            if(c.Hidden || c.Item == null || c.Width == 0 || c.Speed <= 0 || c.Ground == "water" || FluidPorts.For(c, recipe) == null) continue;
            list.Add(choice(c, recipe));
        }
        return list.OrderByDescending(b => b.Buildable).ThenBy(b => b.CraftsPerMin).ThenBy(b => b.Name, StringComparer.Ordinal).ToList();
    }

    private ILookup<string, RecipeProto>? producers;

    /// <summary>Alle Rezepte, bei denen die Ware herauskommt.</summary>
    internal IEnumerable<RecipeProto> RecipesFor(string ware) {
        producers ??= Recipes.Values.SelectMany(r => r.Products.Select(p => (p.Name, Recipe: r))).Distinct().ToLookup(p => p.Name, p => p.Recipe, StringComparer.Ordinal);
        return producers[ware];
    }

    private Dictionary<(string Ware, string Category), RecipeProto>? voids;

    /// <summary>Das Rezept, mit dem ein Verbrenner, eine Entlueftung oder ein Schluckloch die Ware vernichtet.</summary>
    internal RecipeProto? VoidRecipe(string ware, string category) {
        if(voids == null) {
            Dictionary<(string, string), RecipeProto> map = new Dictionary<(string, string), RecipeProto>();
            foreach(RecipeProto r in Recipes.Values) {
                if(r.Category is "py-incineration" or "py-venting" or "py-runoff" && r.Ingredients.Count == 1) map[(r.Ingredients[0].Name, r.Category)] = r;
            }
            voids = map;
        }
        return voids.GetValueOrDefault((ware, category));
    }

    internal CrafterProto? Crafter(string name) => Crafters.FirstOrDefault(c => c.Name == name);

    private BuildingChoice choice(CrafterProto c, RecipeProto recipe) {
        ModuleProto? module = moduleFor(c, recipe);
        double speed = 1 + c.BaseSpeed / 100, productivity = c.BaseProductivity / 100, consumption = 1;
        if(module != null) {
            speed += c.ModuleSlots * module.Effects.GetValueOrDefault("speed") / 100;
            productivity += c.ModuleSlots * module.Effects.GetValueOrDefault("productivity") / 100;
            consumption += c.ModuleSlots * module.Effects.GetValueOrDefault("consumption") / 100;
        }
        // Ein Gebaeude, das ohne seine Module steht, laeuft auch mit null Tempo noch ganz wenig.
        speed = Math.Max(c.BaseSpeed < 0 ? 0.0001 : 0.2, speed) * c.Speed;
        double watt = c.Energy.UsageW * Math.Max(0.2, consumption);
        (string? fuel, string fuelType, double perSecond) = fuelFor(c, watt);
        return new BuildingChoice {
            Name = c.Name, Width = c.Width, Height = c.Height, 
            // Ohne sein eigenes Modul steht so ein Gebaeude, also braucht es auch das.
            Buildable = CanBuild(c.Item!) && (module != null || c.BaseSpeed > -100),
            CraftsPerMin = 60 * speed / recipe.EnergyRequired, Speed = speed,
            Module = module?.Name, ModuleCount = module == null ? 0 : c.ModuleSlots, Productivity = productivity,
            Energy = c.Energy.Type, Fuel = fuel, FuelType = fuelType, FuelPerMin = perSecond * 60,
            Burnt = fuel == null || fuelType != "item" ? null : Items.GetValueOrDefault(fuel)?.Burnt,
            PowerW = c.Energy.Type == "electric" ? watt + c.Energy.DrainW : 0
        };
    }

    /// <summary>
    /// Tier- und Pflanzengebaeude von Pyanodons arbeiten ohne ihr eigenes Modul fast nicht. Nur das setzen wir
    /// voraus; Tempo- und Produktivitaetsmodule bleiben die Entscheidung des Benutzers.
    /// </summary>
    private ModuleProto? moduleFor(CrafterProto c, RecipeProto recipe) {
        if(c.ModuleSlots == 0 || c.ModuleCategories == null) return null;
        return Modules.Values
            .Where(m => !generalModules.Contains(m.Category) && c.ModuleCategories.Contains(m.Category) && recipe.ModuleCategories?.Contains(m.Category) != false)
            .Where(m => m.Effects.GetValueOrDefault("speed") > 0 && (recipe.AllowProductivity || m.Effects.GetValueOrDefault("productivity") <= 0) && CanBuild(m.Name))
            .OrderByDescending(m => m.Effects.GetValueOrDefault("speed")).ThenBy(m => m.Name, StringComparer.Ordinal).FirstOrDefault();
    }

    private (string? Name, string Type, double PerSecond) fuelFor(CrafterProto c, double watt) {
        EnergyProto e = c.Energy;
        if(e.Type == "burner") {
            ItemProto? fuel = Items.Values
                .Where(i => i.FuelValue > 0 && i.FuelCategories.Any(e.FuelCategories.Contains))
                // Holz ist im Netz der uebliche Brennstoff, es hinterlaesst auch keine Asche.
                .OrderByDescending(i => Suppliers(i.Name) > 0).ThenByDescending(i => i.Name == "wood").ThenBy(i => i.Burnt != null)
                .ThenByDescending(i => Suppliers(i.Name)).ThenByDescending(i => i.FuelValue).ThenBy(i => i.Name, StringComparer.Ordinal).FirstOrDefault();
            return fuel == null ? (null, "item", 0) : (fuel.Name, "item", watt / e.Effectivity / fuel.FuelValue);
        }
        if(e.Type != "fluid") return (null, "item", 0);
        string? name = c.FluidBoxes.FirstOrDefault(b => b.Energy)?.Filter;
        FluidProto? fluid = name != null ? Fluids.GetValueOrDefault(name) : Fluids.Values
            .Where(f => f.FuelValue > 0)
            .OrderByDescending(f => Suppliers(f.Name)).ThenBy(f => f.Name, StringComparer.Ordinal).FirstOrDefault();
        if(fluid == null) return (null, "fluid", 0);
        double perSecond = e.FluidPerSecond > 0 ? e.FluidPerSecond : fluid.FuelValue > 0 ? watt / e.Effectivity / fluid.FuelValue : 0;
        return (fluid.Name, "fluid", perSecond);
    }

    // --------------------------------------------------------------- Bauteile

    /// <summary>
    /// Die Stationsmodule haben gelbe Belts und einfache Inserter; dabei bleibt es, bis jemand schnellere braucht.
    /// Schnelle Inserter kommen nur vor, wo der einfache nicht reicht.
    /// </summary>
    internal LayoutParts Parts() {
        LayoutParts standard = new LayoutParts();
        LogisticProto? belt = Logistics.GetValueOrDefault(standard.Belt), under = Logistics.GetValueOrDefault(standard.Underground);
        LogisticProto? pipe = Logistics.GetValueOrDefault(standard.PipeToGround), pole = Logistics.GetValueOrDefault(standard.Pole);
        InserterKind kind(InserterKind fallback) =>
            Logistics.TryGetValue(fallback.Name, out LogisticProto? i) && i.RotationSpeed > 0
                ? fallback with { PerSecond = PerSecond(i) } : fallback;
        return new LayoutParts {
            BeltPerSecond = belt?.ItemsPerSecond ?? standard.BeltPerSecond,
            BeltReach = under?.MaxDistance ?? standard.BeltReach,
            PipeReach = pipe?.MaxDistance ?? standard.PipeReach,
            PoleCover = pole == null ? standard.PoleCover : (int)Math.Floor(pole.SupplyRadius),
            PoleReach = pole?.WireDistance ?? standard.PoleReach,
            StationPerSecond = 12 * kind(standard.Inserter).PerSecond,
            Inserter = kind(standard.Inserter),
            LongInserter = kind(standard.LongInserter),
            FastInserter = CanBuild(standard.FastInserter!.Name) ? kind(standard.FastInserter) : null
        };
    }

    /// <summary>Waren je Sekunde eines Inserters von Belt zu Maschine: eine halbe Drehung hin, eine zurueck.</summary>
    internal static double PerSecond(LogisticProto inserter) =>
        60 / (2 * Math.Ceiling(0.5 / inserter.RotationSpeed)) * (1 + inserter.StackBonus);

    /// <summary>Blueprint-Felder der Maschine: Module liegen als Bestellung darin und werden nach dem Bau eingesetzt.</summary>
    internal static JsonObject MachineExtra(BuildingChoice building) {
        JsonObject extra = new JsonObject();
        if(building.Module == null) return extra;
        JsonArray slots = new JsonArray();
        for(int i = 0; i < building.ModuleCount; i++) slots.Add(new JsonObject { ["inventory"] = 4, ["stack"] = i });
        extra["items"] = new JsonArray(new JsonObject {
            ["id"] = new JsonObject { ["name"] = building.Module },
            ["items"] = new JsonObject { ["in_inventory"] = slots }
        });
        return extra;
    }

    /// <summary>Dazu eine Bestellung fuer den ersten Zutatenplatz.</summary>
    internal static JsonObject WithStock(JsonObject? machine, string item, int count) {
        JsonObject extra = machine?.DeepClone().AsObject() ?? new JsonObject();
        JsonArray orders = extra["items"]?.AsArray() ?? new JsonArray();
        orders.Add(new JsonObject {
            ["id"] = new JsonObject { ["name"] = item },
            ["items"] = new JsonObject { ["in_inventory"] = new JsonArray(new JsonObject { ["inventory"] = 2, ["stack"] = 0, ["count"] = count }) }
        });
        extra["items"] = orders;
        return extra;
    }
}

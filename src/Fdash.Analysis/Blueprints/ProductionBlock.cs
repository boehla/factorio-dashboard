using Fdash.Analysis.Blueprints.Layout;
using Fdash.Core;

namespace Fdash.Analysis.Blueprints;

/// <summary>Menge einer Ware im fertigen Block.</summary>
public sealed class WareFlow {
    public string Item { get; init; } = "";
    public string Type { get; init; } = "item";
    /// <summary><see cref="BlockStation.Deliver"/> oder <see cref="BlockStation.Request"/>.</summary>
    public string Role { get; init; } = BlockStation.Request;
    public double PerMin { get; init; }
    /// <summary>Haltestellen fuer diese Ware; mehr als eine, wenn ein Belt nicht reicht.</summary>
    public int Stations { get; set; }
    /// <summary>Faellt nebenbei an; <see cref="Mode"/> sagt, was damit geschieht.</summary>
    public bool Byproduct { get; init; }
    /// <summary>Einer aus <see cref="ByproductModes"/>, sonst null.</summary>
    public string? Mode { get; init; }
    /// <summary>Was fuer dieses Nebenprodukt moeglich ist.</summary>
    public List<string> Modes { get; init; } = new List<string>();
    /// <summary>Kein Bestandteil des Rezepts, sondern Brennstoff der Maschinen oder dessen Asche.</summary>
    public bool Fuel { get; init; }
}

/// <summary>Was mit einem Nebenprodukt geschieht.</summary>
public static class ByproductModes {
    /// <summary>Ein Zug holt es ab; ist die Station voll, bleiben die Maschinen stehen.</summary>
    public const string Block = "block";
    /// <summary>Ein Zug holt es ab; was nicht mehr hineinpasst, wird vernichtet.</summary>
    public const string Overflow = "overflow";
    /// <summary>Keine Station, alles wird vernichtet.</summary>
    public const string Drain = "drain";
}

/// <summary>Der Versuch, die Maschinen in den Block zu setzen.</summary>
public sealed class BlockProduction {
    public int Machines { get; init; }
    public string Building { get; init; } = "";
    /// <summary>Alle Gebaeude, die das Rezept ausfuehren, die Vorauswahl zuerst.</summary>
    public List<BuildingChoice> Buildings { get; init; } = new List<BuildingChoice>();
    public bool Ok => Failure == null;
    /// <summary>
    /// old_mod | no_building | heat | no_fuel | special_pipes | missing_station | fluid_limit | too_many_solids | inserter_limit |
    /// too_many_stations | belt_limit | no_space | no_route | timeout.
    /// </summary>
    public string? Failure { get; set; }
    /// <summary>Die Ware, um die es bei <see cref="Failure"/> geht.</summary>
    public string? FailureItem { get; set; }
    /// <summary>
    /// Unter 1, wenn an eine Maschine nicht genug Inserter passen oder sie allein schon mehr als einen Belt fuellt:
    /// So weit laesst sie sich auslasten. Die Mengen in <see cref="Flows"/> beruecksichtigen das.
    /// </summary>
    public double Load { get; init; } = 1;
    /// <summary>Scheitert es nur an der Zahl der Maschinen: so viele gehen.</summary>
    public int? Fits { get; set; }
    public List<WareFlow> Flows { get; init; } = new List<WareFlow>();
    public int Rows { get; set; }
    public double PowerW { get; init; }
    /// <summary>Welche Anordnung es geworden ist, fuers Fehlersuchen.</summary>
    public string Variant { get; set; } = "";
}

/// <summary>Rechnet ein Rezept mit N Maschinen in einen Auftrag fuer den <see cref="BlockLayouter"/> um.</summary>
internal sealed class ProductionBlock {
    private readonly LayoutRequest? request;

    public BlockProduction Plan { get; }
    public LayoutResult? Result { get; private set; }

    /// <param name="main">Das Produkt, um das es geht; alle anderen sind Nebenprodukte.</param>
    /// <param name="byproducts">Ware -&gt; <see cref="ByproductModes"/>; ohne Angabe holt sie der Zug, Asche wird verbrannt.</param>
    /// <param name="local">Ob eine Zutat vor Ort entsteht und deshalb keine Station bekommt.</param>
    /// <param name="load">Auslastung, mit der gerechnet wird.</param>
    public ProductionBlock(ProductionCatalog catalog, RecipeProto recipe, int machines, string? building, string main,
            IReadOnlyDictionary<string, string> byproducts, Func<string, bool> local, double load = 1) {
        List<BuildingChoice> choices = catalog.Ready ? catalog.BuildingsFor(recipe) : new List<BuildingChoice>();
        BuildingChoice? choice = choices.FirstOrDefault(b => b.Name == building) ?? choices.FirstOrDefault();
        Plan = new BlockProduction {
            Machines = machines, Building = choice?.Name ?? "", Buildings = choices, PowerW = machines * (choice?.PowerW ?? 0) * load, Load = load
        };
        if(choice == null) {
            Plan.Failure = catalog.Ready ? "no_building" : "old_mod";
            return;
        }
        if(choice.Energy == "heat") Plan.Failure = "heat";
        else if((choice.Energy == "burner" || choice.Energy == "fluid") && choice.Fuel == null) Plan.Failure = "no_fuel";
        if(Plan.Failure != null) return;

        CrafterProto crafter = catalog.Crafter(choice.Name)!;
        double crafts = choice.CraftsPerMin / 60 * load;
        List<(string Name, string Type, bool Output, double PerMachine)> amounts = new List<(string, string, bool, double)>();
        void add(string name, string type, bool output, double perSecond) {
            // Ein Rezept kann dieselbe Ware mehrfach nennen, und Kohle kann Zutat und Brennstoff zugleich sein.
            int known = amounts.FindIndex(w => w.Name == name && w.Output == output);
            if(known >= 0) amounts[known] = (name, type, output, amounts[known].PerMachine + perSecond);
            else amounts.Add((name, type, output, perSecond));
        }
        foreach(RecipeIo p in recipe.Products) {
            double catalyst = Math.Min(p.Amount, p.IgnoredByProductivity ?? 0);
            add(p.Name, p.Type, true, (p.Amount + (p.Amount - catalyst) * choice.Productivity) * crafts);
        }
        foreach(RecipeIo i in recipe.Ingredients) add(i.Name, i.Type, false, i.Amount * crafts);
        if(choice.Fuel != null) add(choice.Fuel, choice.FuelType, false, choice.FuelPerMin / 60 * load);
        if(choice.Burnt != null) add(choice.Burnt, "item", true, choice.FuelPerMin / 60 * load);
        List<LayoutWare> wares = new List<LayoutWare>();
        foreach((string name, string type, bool output, double perMachine) in amounts) {
            bool fluid = type == "fluid", byproduct = output && name != main;
            bool fuel = output ? name == choice.Burnt && recipe.Products.All(p => p.Name != name)
                : name == choice.Fuel && recipe.Ingredients.All(i => i.Name != name);
            List<string> modes = new List<string>();
            List<DrainModule> drains = new List<DrainModule>();
            string? mode = null;
            if(byproduct) {
                modes.Add(ByproductModes.Block);
                if(DrainCatalog.For(name, fluid, true, catalog).Count > 0) modes.Add(ByproductModes.Overflow);
                if(DrainCatalog.For(name, fluid, false, catalog).Count > 0) modes.Add(ByproductModes.Drain);
                mode = byproducts.TryGetValue(name, out string? wanted) && modes.Contains(wanted) ? wanted
                    : fuel && modes.Contains(ByproductModes.Drain) ? ByproductModes.Drain : ByproductModes.Block;
                if(mode != ByproductModes.Block) drains = DrainCatalog.For(name, fluid, mode == ByproductModes.Overflow, catalog);
            }
            bool station = output ? mode != ByproductModes.Drain : !local(name);
            if(!output && !station && !fluid) (Plan.Failure, Plan.FailureItem) = ("missing_station", name);
            // Zwischen Waggon und Block sitzt an jeder Fluid-Station eine Pumpe.
            if(fluid && station && perMachine * machines > catalog.PumpPerSecond) (Plan.Failure, Plan.FailureItem) = ("fluid_limit", name);
            wares.Add(new LayoutWare { Name = name, Type = type, Output = output, PerMachine = perMachine, Station = station, Drains = drains });
            Plan.Flows.Add(new WareFlow {
                Item = name, Type = type, Role = output ? BlockStation.Deliver : BlockStation.Request,
                PerMin = perMachine * machines * 60, Stations = station ? 1 : 0, Fuel = fuel,
                Byproduct = byproduct, Mode = mode, Modes = modes
            });
        }
        if(Plan.Failure != null) return;

        List<MachineView> views = MachineView.All(crafter, recipe, choice.FuelType == "fluid" ? choice.Fuel : null);
        if(views.Count == 0) {
            Plan.Failure = "special_pipes";
            return;
        }
        request = new LayoutRequest {
            Building = choice.Name, Recipe = crafter.Type == "furnace" ? null : recipe.Name, Machines = machines, Views = views,
            Wares = wares, Parts = catalog.Parts(), MachineExtra = ProductionCatalog.MachineExtra(choice)
        };
    }

    /// <param name="prepare">Baut die Stationen in der gewuenschten Reihenfolge und meldet den freien Platz.</param>
    public bool Solve(Func<IReadOnlyList<Stop>, Ground> prepare, TimeSpan limit, CancellationToken cancel) {
        if(request == null) return false;
        BlockLayouter layouter = new BlockLayouter(request, prepare, limit, cancel);
        Result = layouter.Solve();
        Attempts = layouter.Attempts;
        Plan.Failure = layouter.Failure;
        if(Result == null) return false;
        Plan.Rows = Result.Rows;
        Plan.Variant = Result.Variant;
        foreach(WareFlow f in Plan.Flows) {
            f.Stations = Result.Stops.Count(s => s.Ware.Name == f.Item && s.Ware.Output == (f.Role == BlockStation.Deliver));
        }
        return true;
    }

    /// <summary>Woran die einzelnen Varianten gescheitert sind.</summary>
    public IReadOnlyDictionary<string, int> Attempts { get; private set; } = new Dictionary<string, int>();
}

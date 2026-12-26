using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Fdash.Analysis.Blueprints.Layout;
using Fdash.Core;

namespace Fdash.Analysis.Blueprints;

/// <summary>
/// Legt fuer ein Rezept fest, welche Stationen der Block braucht, wie sie heissen
/// und welche einen Zug mitbringen.
///
/// Der heikle Teil sind die Namen. Ein Blueprint mit falschem Stationsnamen sieht
/// fertig aus und wird nie beliefert. Deshalb zaehlt, was die vorhandenen Zuege
/// der Ware wirklich anfahren, und erst danach das Namensschema: so heisst die
/// Abnahme von <c>steel-plate</c> im echten Netz <c>[recipe=steel-from-barrels]…</c>.
/// </summary>
public sealed partial class StationBlockPlanner {
    private const string deliverSuffix = "[virtual-signal=signal-input]";
    private const string requestSuffix = "[virtual-signal=signal-output]";

    private const int maxMachines = 200;
    private static readonly TimeSpan solveLimit = TimeSpan.FromSeconds(12), searchLimit = TimeSpan.FromSeconds(5);
    // Hier hilft vielleicht ein anderes Gebaeude: groesser, mit anderen Anschluessen oder ohne Brennstoff.
    private static readonly HashSet<string> buildingFailures = new HashSet<string> { "too_many_solids", "inserter_limit", "no_fuel", "heat", "special_pipes" };
    // Daran aendert eine kleinere Zahl an Maschinen etwas.
    private static readonly HashSet<string> sizeFailures = new HashSet<string> { "too_many_stations", "belt_limit", "fluid_limit", "no_space", "no_route", "timeout" };

    private readonly TrainGroupIndex groups;
    private readonly IReadOnlyDictionary<string, int> stations;
    private readonly IReadOnlySet<string> onSite;
    private readonly ProductionCatalog? catalog;

    /// <param name="stations">Stationsname -&gt; Anzahl Haltestellen auf dieser Oberflaeche.</param>
    /// <param name="catalog">Gebaeudedaten; ohne sie gibt es nur Stationen.</param>
    public StationBlockPlanner(TrainGroupIndex groups, IReadOnlyDictionary<string, int> stations, IReadOnlySet<string> onSite,
            ProductionCatalog? catalog = null) {
        this.catalog = catalog;
        this.groups = groups;
        this.stations = stations;
        this.onSite = onSite;
    }

    /// <param name="item">Das Produkt, um das es geht; null oder unbekannt = Hauptprodukt des Rezepts.</param>
    public StationBlockPlan Plan(RecipeProto recipe, string? item, StationBlockOptions options, CancellationToken cancel = default) {
        // Reihenfolge wie in den echten Bloecken: Lieferung, Fluid-Abnahme, Item-Abnahme.
        List<BlockStation> list = new List<BlockStation>();
        string main = recipe.Products.FirstOrDefault(p => p.Name == item)?.Name ?? recipe.MainProduct ?? recipe.Products.FirstOrDefault()?.Name ?? recipe.Name;
        foreach(RecipeIo p in recipe.Products.OrderByDescending(p => p.Name == main)) add(list, p, BlockStation.Deliver);
        foreach(RecipeIo i in recipe.Ingredients.OrderByDescending(i => i.Type == "fluid")) add(list, i, BlockStation.Request);
        foreach(BlockStation s in list) decide(s, options);

        StationBlockPlan plan = new StationBlockPlan {
            Recipe = recipe.Name,
            Label = main,
            Stations = list,
            TrainDataKnown = groups.Known,
            MaxStations = StationBlockBuilder.MaxStations
        };
        if(options.Machines > 0 && catalog != null) {
            planProduction(plan, recipe, main, options, catalog, cancel);
            return plan;
        }
        List<BlockStation> included = list.Where(s => s.Included).ToList();
        if(included.Count == 0) {
            plan.Error = "no_stations";
        } else if(included.Count > StationBlockBuilder.MaxStations) {
            plan.Error = "too_many_stations";
        } else {
            StationBlockBuilder builder = new StationBlockBuilder();
            foreach(BlockStation s in included) builder.Add(s, s.Train ? trainFor(s) : null);
            plan.Blueprint = BlueprintCodec.Encode(builder.Build($"Block {main}", main, iconType(recipe, main)));
            plan.Entities = builder.EntityCount;
            plan.Trains = included.Count(s => s.Train);
        }
        return plan;
    }

    private static string iconType(RecipeProto recipe, string main) =>
        recipe.Products.Concat(recipe.Ingredients).FirstOrDefault(p => p.Name == main)?.Type ?? "item";

    /// <summary>
    /// Stationen samt Maschinen. Geht es sich nicht aus, bleibt der Blueprint leer und
    /// <see cref="BlockProduction.Failure"/> sagt warum.
    /// </summary>
    private void planProduction(StationBlockPlan plan, RecipeProto recipe, string main, StationBlockOptions options, ProductionCatalog catalog,
            CancellationToken cancel) {
        bool local(string name) => options.Include.TryGetValue($"{BlockStation.Request}:{name}", out bool include) ? !include : onSite.Contains(name);
        ProductionBlock block(int machines, string? building, double load) =>
            new ProductionBlock(catalog, recipe, machines, building, main, options.Byproducts, local, load);

        List<BlockStation> wares = plan.Stations.ToList();
        void stationsFor(BlockProduction p) {
            // Brennstoff und Asche stehen nicht im Rezept, brauchen aber auch eine Station.
            foreach(WareFlow f in p.Flows) {
                BlockStation? s = wares.FirstOrDefault(s => s.Role == f.Role && s.Item == f.Item);
                if(s == null) {
                    s = new BlockStation { Item = f.Item, Type = f.Type, Role = f.Role, OnSite = onSite.Contains(f.Item) };
                    decide(s, options);
                    wares.Add(s);
                }
                s.Included = f.Stations > 0;
                s.Train = s.Included && options.Trains && s.NoTrain == null;
            }
        }

        StationBlockBuilder builder = new StationBlockBuilder(true);
        BlockStation stationOf(Stop stop) => wares.First(s => s.Key == (stop.Ware.Output ? BlockStation.Deliver : BlockStation.Request) + ":" + stop.Ware.Name);
        Ground prepare(IReadOnlyList<Stop> stops) {
            builder = new StationBlockBuilder(true);
            foreach(BlockStation s in stops.Select(stationOf)) builder.Add(s, s.Train ? trainFor(s) : null);
            return builder.Survey(stops);
        }
        bool solve(ProductionBlock b, TimeSpan limit) {
            stationsFor(b.Plan);
            return b.Solve(prepare, limit, cancel);
        }

        int machines = Math.Min(options.Machines, maxMachines);
        ProductionBlock production = block(machines, options.Building, 1);
        if(!solve(production, solveLimit)) {
            ProductionBlock? better = null;
            Stopwatch clock = Stopwatch.StartNew();
            string failure = production.Plan.Failure ?? "";
            if(buildingFailures.Contains(failure) && options.Building == null) {
                foreach(BuildingChoice b in production.Plan.Buildings.Where(b => b.Buildable && b.Name != production.Plan.Building)) {
                    ProductionBlock other = block(machines, b.Name, 1);
                    if(better == null && clock.Elapsed < searchLimit && solve(other, searchLimit)) better = other;
                }
            }
            // Fehlt an der Maschine Platz fuer Inserter oder ist schon eine einzige zu schnell fuer den Belt,
            // hilft nur, sie langsamer laufen zu lassen.
            bool crowded = failure == "inserter_limit"
                || better == null && failure == "belt_limit" && !solve(block(1, production.Plan.Building, 1), searchLimit);
            ProductionBlock? slower(int n) {
                for(double load = 0.8; load > 0.15 && clock.Elapsed < searchLimit; load *= 0.8) {
                    ProductionBlock b = block(n, production.Plan.Building, load);
                    if(solve(b, searchLimit - clock.Elapsed)) return b;
                }
                return null;
            }
            if(crowded) better ??= slower(machines);
            if(better == null && (crowded || sizeFailures.Contains(failure))) {
                bool fits(int n) => clock.Elapsed < searchLimit
                    && (crowded ? slower(n) != null : solve(block(n, production.Plan.Building, 1), searchLimit - clock.Elapsed));
                int low = 0, high = machines;
                while(high - low > 1) {
                    int middle = (low + high) / 2;
                    if(fits(middle)) low = middle;
                    else high = middle;
                }
                // Mehr Maschinen teilen sich manchmal guenstiger auf Reihen auf als etwas weniger.
                for(int n = Math.Min(machines - 1, low + 8); n > low + 1; n--) {
                    if(fits(n)) low = n;
                }
                production.Plan.Fits = low > 0 ? low : null;
            }
            production = better ?? production;
        }
        stationsFor(production.Plan);
        plan.Production = production.Plan;
        plan.Stations.Clear();
        plan.Stations.AddRange(wares.Where(s => production.Plan.Flows.Count == 0 || production.Plan.Flows.Any(f => f.Role == s.Role && f.Item == s.Item)));
        if(production.Result == null) {
            plan.Error = "no_layout";
            return;
        }
        LayoutResult layout = production.Result;
        prepare(layout.Stops);
        builder.AddProduction(layout);
        foreach(WareFlow f in production.Plan.Flows) {
            plan.Stations.First(s => s.Role == f.Role && s.Item == f.Item).Stops = f.Stations;
        }
        plan.Blueprint = BlueprintCodec.Encode(builder.Build($"Block {main} x{production.Plan.Machines}", main, iconType(recipe, main)));
        plan.Entities = builder.EntityCount;
        plan.Trains = layout.Stops.Count(s => stationOf(s).Train);
    }

    // Ein Rezept kann dieselbe Ware mehrfach nennen; eine Station reicht dafuer.
    private void add(List<BlockStation> list, RecipeIo io, string role) {
        if(list.Any(s => s.Role == role && s.Item == io.Name)) return;
        list.Add(new BlockStation {
            Item = io.Name, Type = io.Type, Role = role, OnSite = onSite.Contains(io.Name),
            MinTemperature = io.MinTemperature ?? io.Temperature, MaxTemperature = io.MaxTemperature ?? io.Temperature
        });
    }

    [GeneratedRegex(@"(\d+)\s*°\s*C")]
    private static partial Regex temperature();

    /// <summary>
    /// Ob der Stationsname zur Temperatur des Rezepts passt: 1 = nennt eine passende, 0 = nennt keine oder dem
    /// Rezept ist sie egal, -1 = nennt eine falsche.
    /// </summary>
    private static int warmth(StationChoice choice, BlockStation s) {
        Match m = temperature().Match(choice.Name);
        if(!m.Success || (s.MinTemperature == null && s.MaxTemperature == null)) return 0;
        double degrees = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return degrees >= (s.MinTemperature ?? degrees) && degrees <= (s.MaxTemperature ?? degrees) ? 1 : -1;
    }

    private void decide(BlockStation s, StationBlockOptions options) {
        s.Choices = choices(s).OrderByDescending(c => warmth(c, s)).ToList();
        string standard = $"[{s.Type}={s.Item}]{suffix(s.Role)}";
        StationChoice? usual = s.Choices.FirstOrDefault(c => warmth(c, s) > 0)
            ?? s.Choices.FirstOrDefault(c => c.Name == standard && c.Trains > 0)
            ?? s.Choices.FirstOrDefault(c => warmth(c, s) == 0);
        s.Station = usual?.Name ?? standard;
        if(options.Names.TryGetValue(s.Key, out string? wanted) && s.Choices.Any(c => c.Name == wanted)) s.Station = wanted;
        if(s.Choices.Count == 0) s.Choices.Add(new StationChoice(standard, 0));

        s.Included = options.Include.TryGetValue(s.Key, out bool include) ? include : !s.OnSite;
        s.NoTrain = whyNoTrain(s);
        s.Train = s.Included && options.Trains && s.NoTrain == null;
    }

    /// <summary>Namen, unter denen diese Ware im Netz laeuft, der meistbefahrene zuerst.</summary>
    private List<StationChoice> choices(BlockStation s) {
        Dictionary<string, int> trains = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach(TrainGroup g in groups.Groups) {
            if(!g.Carries(s.Item, s.Type)) continue;
            List<string> stops = g.Stations.Where(n => hasRole(StationNames.Parse(n), s.Role)).Distinct().ToList();
            foreach(string stop in stops) {
                // Faehrt die Gruppe mehrere Ziele an, gehoeren nur die mit dem richtigen Namen zur Ware.
                if(stops.Count > 1 && !isWare(StationNames.Parse(stop), s)) continue;
                trains[stop] = trains.GetValueOrDefault(stop) + g.Trains;
            }
        }
        foreach(string name in stations.Keys) {
            StationLabel label = StationNames.Parse(name);
            if(hasRole(label, s.Role) && isWare(label, s)) trains.TryAdd(name, 0);
        }
        return trains.Select(kv => new StationChoice(kv.Key, kv.Value))
            .OrderByDescending(c => c.Trains)
            .ThenByDescending(c => stations.GetValueOrDefault(c.Name))
            .ThenBy(c => c.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Den Zug bringt im Netz immer die Abnahmestation mit, die Lieferstation nie. Ohne
    /// Lieferant wuerde der Zug nur im Block stehen und die Station blockieren.
    /// </summary>
    private string? whyNoTrain(BlockStation s) {
        if(s.Role == BlockStation.Deliver) return "delivery";
        TrainGroup? group = groupFor(s);
        if(group != null && group.Cars.Count > 2) return "long_train";
        return hasSupplier(s) ? null : "no_supplier";
    }

    /// <summary>Steht irgendwo eine Lieferstation dieser Ware, auch unter abweichendem Namen?</summary>
    private bool hasSupplier(BlockStation s) {
        if(stations.Keys.Select(StationNames.Parse).Any(l => hasRole(l, BlockStation.Deliver) && isWare(l, s))) return true;
        return groups.Groups.Where(g => g.Carries(s.Item, s.Type)).SelectMany(g => g.Stations)
            .Any(n => stations.ContainsKey(n) && hasRole(StationNames.Parse(n), BlockStation.Deliver));
    }

    private TrainGroup? groupFor(BlockStation s) => groups.Groups
        .Where(g => g.Stations.Contains(s.Station) && g.Carries(s.Item, s.Type))
        .OrderByDescending(g => g.Trains).FirstOrDefault();

    private BlockTrain trainFor(BlockStation s) {
        string wagon = s.Type == "fluid" ? "fluid-wagon" : "cargo-wagon";
        TrainGroup? group = groupFor(s);
        if(group != null) {
            return new BlockTrain(group.Name, group.Records, group.Interrupts,
                group.Cars.Count > 0 ? group.Cars[0] : "locomotive",
                group.Cars.Count > 1 ? group.Cars[1] : wagon,
                group.Fuel ?? groups.CommonFuel);
        }
        // Neue Ware: der uebliche Fahrplan, laden bis voll und abladen bis leer.
        string name = s.Station.Replace(suffix(s.Role), "", StringComparison.Ordinal);
        return new BlockTrain(name, BlockTrain.Shuttle(name + deliverSuffix, name + requestSuffix),
            groups.CommonInterrupts, "locomotive", wagon, groups.CommonFuel);
    }

    private static string suffix(string role) => role == BlockStation.Deliver ? deliverSuffix : requestSuffix;

    private static bool hasRole(StationLabel label, string role) =>
        role == BlockStation.Deliver ? label.Provides : label.Requests;

    private static bool isWare(StationLabel label, BlockStation s) => label.Item == s.Item && label.Type == s.Type;
}

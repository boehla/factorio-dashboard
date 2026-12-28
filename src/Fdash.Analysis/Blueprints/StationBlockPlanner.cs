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

    private const int maxMachines = 1000;
    /// <summary>So viele Zellen darf ein Block breit und hoch sein.</summary>
    public const int MaxCells = 2;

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
    public StationBlockPlan Plan(RecipeProto recipe, string? item, StationBlockOptions options, CancellationToken cancel = default) =>
        planned(recipe, item, options, cancel).WithStarter(options.Initial);

    private StationBlockPlan planned(RecipeProto recipe, string? item, StationBlockOptions options, CancellationToken cancel) {
        string main = mainOf(recipe, item);
        StationBlockPlan result = options.ChainFrom == null ? plan(recipe, item, options, cancel)
            : PlanChain(options.ChainFrom, main, options.Most ? null : options.ChainPerMin, options, null, cancel);
        result.ChainRaws = ChainRaws(main);
        return result;
    }

    private static string mainOf(RecipeProto recipe, string? item) =>
        recipe.Products.FirstOrDefault(p => p.Name == item)?.Name ?? recipe.MainProduct ?? recipe.Products.FirstOrDefault()?.Name ?? recipe.Name;

    private StationBlockPlan plan(RecipeProto recipe, string? item, StationBlockOptions options, CancellationToken cancel) {
        // Reihenfolge wie in den echten Bloecken: Lieferung, Fluid-Abnahme, Item-Abnahme.
        List<BlockStation> list = new List<BlockStation>();
        string main = mainOf(recipe, item);
        foreach(RecipeIo p in recipe.Products.OrderByDescending(p => p.Name == main)) add(list, p, BlockStation.Deliver);
        foreach(RecipeIo i in recipe.Ingredients.OrderByDescending(i => i.Type == "fluid")) add(list, i, BlockStation.Request);
        foreach(BlockStation s in list) decide(s, options);

        bool full = !options.StationsOnly && (options.Machines > 0 || options.Most) && catalog != null;
        BlockProduction? counted = options.StationsOnly && options.Machines > 0 && catalog != null ? countStops(list, recipe, main, options, catalog) : null;
        StationBlockPlan plan = new StationBlockPlan {
            Recipe = recipe.Name,
            Label = main,
            Stations = list,
            TrainDataKnown = groups.Known,
            Building = counted?.Building,
            Buildings = counted?.Buildings ?? new List<BuildingChoice>(),
            MaxStations = Enumerable.Range(1, 30).Last(n => holds(stopsOf(list).Take(n)))
        };
        if(full) return planProduction(plan, recipe, main, options, catalog!, cancel);
        List<BlockStation> included = stopsOf(list).ToList();
        if(included.Count == 0) {
            plan.Error = "no_stations";
        } else if(!holds(included)) {
            plan.Error = "too_many_stations";
        } else {
            StationBlockBuilder builder = new StationBlockBuilder();
            foreach(BlockStation s in included) builder.Add(s, s.Train ? trainFor(s, options.Fuel) : null);
            plan.Blueprint = BlueprintCodec.Encode(builder.Build($"Block {main}", main, iconType(recipe, main)));
            plan.Entities = builder.EntityCount;
            plan.Trains = included.Sum(s => s.Train ? s.TrainsPerStop : 0);
        }
        return plan;
    }

    /// <summary>Jede Haltestelle einzeln, die einer Ware untereinander.</summary>
    private static IEnumerable<BlockStation> stopsOf(IEnumerable<BlockStation> stations) =>
        stations.Where(s => s.Included).SelectMany(s => Enumerable.Repeat(s, s.Stops));

    /// <summary>Mengen und Haltestellen fuer einen Block, dessen Maschinen der Benutzer selbst setzt; alles kommt und geht mit dem Zug.</summary>
    private BlockProduction countStops(List<BlockStation> list, RecipeProto recipe, string main, StationBlockOptions options, ProductionCatalog catalog) {
        ProductionBlock block = new ProductionBlock(catalog, recipe, Math.Min(options.Machines, maxMachines), options.Building, main,
            new Dictionary<string, string>(), (_, _) => IngredientSources.Station);
        foreach(WareFlow f in block.Plan.Flows) {
            BlockStation? s = list.FirstOrDefault(s => s.Role == f.Role && s.Item == f.Item);
            if(s == null) {
                // Brennstoff und Asche stehen nicht im Rezept.
                s = new BlockStation { Item = f.Item, Type = f.Type, Role = f.Role, OnSite = onSite.Contains(f.Item) };
                decide(s, options);
                // Reihenfolge wie immer: Lieferung, Fluid-Abnahme, Item-Abnahme.
                int rank(BlockStation x) => x.Role == BlockStation.Deliver ? 0 : x.Type == "fluid" ? 1 : 2;
                list.Insert(list.TakeWhile(x => rank(x) <= rank(s)).Count(), s);
            }
            s.PerMin = f.PerMin;
            s.Stops = block.StopsFor(f);
        }
        return block.Plan;
    }

    private static bool holds(IEnumerable<BlockStation> stations, int cellsHigh = 1) {
        List<BlockStation> all = stations.ToList();
        return StationBlockBuilder.Holds(all.Count(s => s.Type != "fluid"), all.Count(s => s.Type == "fluid"), cellsHigh);
    }

    private static string iconType(RecipeProto recipe, string main) =>
        recipe.Products.Concat(recipe.Ingredients).FirstOrDefault(p => p.Name == main)?.Type ?? "item";

    /// <summary>
    /// Stationen samt Maschinen. Geht es sich nicht aus, bleibt der Blueprint leer und
    /// <see cref="BlockProduction.Failure"/> sagt warum.
    /// </summary>
    private StationBlockPlan planProduction(StationBlockPlan plan, RecipeProto recipe, string main, StationBlockOptions options, ProductionCatalog catalog,
            CancellationToken cancel) {
        string? source(string name, IReadOnlyList<string> possible) {
            string key = $"{BlockStation.Request}:{name}";
            if(options.Sources.TryGetValue(name, out string? wanted)) return wanted;
            if(options.Include.TryGetValue(key, out bool include)) return include ? IngredientSources.Station : null;
            // In einem anderen Block ging vielleicht etwas, das hier nicht geht; dann zaehlt die Vorauswahl.
            if(options.Remembered.GetValueOrDefault(key)?.Source is string last && possible.Contains(last)) return last;
            return onSite.Contains(name) ? null : catalog.Suppliers(name) > 0 ? IngredientSources.Station : IngredientSources.Unsupplied;
        }
        Dictionary<string, string> byproducts = new Dictionary<string, string>(options.Byproducts);
        foreach((string key, WareChoice choice) in options.Remembered) {
            if(choice.Byproduct != null && key.StartsWith(BlockStation.Deliver + ":", StringComparison.Ordinal)) {
                byproducts.TryAdd(key[(BlockStation.Deliver.Length + 1)..], choice.Byproduct);
            }
        }
        ProductionBlock block(int machines, string? building, double load) =>
            new ProductionBlock(catalog, recipe, machines, building, main, byproducts, source, load);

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

        int wide = Math.Clamp(options.CellsWide, 1, MaxCells), high = Math.Clamp(options.CellsHigh, 1, MaxCells);
        StationBlockBuilder builder = new StationBlockBuilder(true, wide, high);
        BlockStation stationOf(Stop stop) => wares.First(s => s.Key == (stop.Ware.Output ? BlockStation.Deliver : BlockStation.Request) + ":" + stop.Ware.Name);
        Ground prepare(IReadOnlyList<Stop> stops) {
            builder = new StationBlockBuilder(true, wide, high);
            foreach(BlockStation s in stops.Select(stationOf)) builder.Add(s, s.Train ? trainFor(s, options.Fuel) : null);
            return builder.Survey(stops);
        }
        bool classic(ProductionBlock b, TimeSpan limit) {
            stationsFor(b.Plan);
            return b.Solve(prepare, limit, cancel);
        }
        bool dense(ProductionBlock b, bool most, TimeSpan limit) {
            stationsFor(b.Plan);
            return b.SolveDense(prepare, wide, high, most, limit, cancel);
        }
        BlockSearch search = new BlockSearch(block, classic, dense, wide * high == 1, options.Building);
        ProductionBlock production = options.Most ? search.Most(maxMachines) : search.Exactly(Math.Min(options.Machines, maxMachines));
        stationsFor(production.Plan);
        plan.Production = production.Plan;
        plan.Stations.Clear();
        plan.Stations.AddRange(wares.Where(s => production.Plan.Flows.Count == 0 || production.Plan.Flows.Any(f => f.Role == s.Role && f.Item == s.Item)));
        if(production.Result == null) {
            plan.Error = "no_layout";
            return plan;
        }
        LayoutResult layout = production.Result;
        foreach(WareFlow f in production.Plan.Flows) {
            plan.Stations.First(s => s.Role == f.Role && s.Item == f.Item).Stops = f.Stations;
        }
        List<BlockStation> stops = layout.Stops.Select(stationOf).ToList();
        (string Blueprint, int Entities) draw(string label, bool trains, IReadOnlySet<int>? omitted) {
            StationBlockBuilder b = new StationBlockBuilder(true, wide, high);
            foreach(BlockStation s in stops) b.Add(s, trains && s.Train ? trainFor(s, options.Fuel) : null);
            b.AddProduction(layout, omitted);
            return (BlueprintCodec.Encode(b.Build(label, main, iconType(recipe, main))), b.EntityCount);
        }
        StationBlockPlan finished(BlockProduction made, string label, IReadOnlySet<int>? omitted, Func<int, (StationBlockPlan, string)>? split) {
            (string blueprint, int entities) = draw(label, true, omitted);
            return new StationBlockPlan {
                Recipe = plan.Recipe, Label = plan.Label, Stations = plan.Stations, TrainDataKnown = plan.TrainDataKnown, MaxStations = plan.MaxStations,
                Production = made, Blueprint = blueprint, Entities = entities, Trains = stops.Sum(s => s.Train ? s.TrainsPerStop : 0), Split = split
            };
        }
        int all = production.Plan.Machines;
        return finished(production.Plan, $"Block {main} x{all}", null, machines => {
            (BlockProduction reduced, HashSet<int> omitted) = production.Reduced(machines);
            return (finished(reduced, $"Block {main} x{machines} von {all}", omitted, null), draw($"Block {main} x{all} Ausbau", false, null).Blueprint);
        });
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
        WareChoice? last = options.Remembered.GetValueOrDefault(s.Key);
        // Gemerkt vielleicht bei einem Rezept, das dieselbe Ware mit einer anderen Temperatur braucht.
        if(last?.Station != null && s.Choices.Any(c => c.Name == last.Station && warmth(c, s) >= 0)) s.Station = last.Station;
        if(options.Names.TryGetValue(s.Key, out string? wanted) && s.Choices.Any(c => c.Name == wanted)) s.Station = wanted;
        if(s.Choices.Count == 0) s.Choices.Add(new StationChoice(standard, 0));

        s.Included = options.Include.TryGetValue(s.Key, out bool include) ? include : last?.Include ?? !s.OnSite;
        s.NoTrain = whyNoTrain(s);
        s.MostTrains = s.Role == BlockStation.Request && s.NoTrain != "long_train" ? 2 : 1;
        int trains = options.TrainCounts.TryGetValue(s.Key, out int count) ? count : last?.Trains ?? 1;
        s.TrainsPerStop = Math.Clamp(trains, 1, s.MostTrains);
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

    private BlockTrain trainFor(BlockStation s, LocomotiveFuel wanted) {
        string wagon = s.Type == "fluid" ? "fluid-wagon" : "cargo-wagon";
        TrainGroup? group = groupFor(s);
        if(group != null) {
            string locomotive = group.Cars.Count > 0 ? group.Cars[0] : "locomotive";
            (string? usual, IReadOnlyList<int> amounts) = fuelFor(locomotive, group.Fuel ?? groups.CommonFuel, wanted);
            return new BlockTrain(group.Name, group.Records, group.Interrupts, locomotive, group.Cars.Count > 1 ? group.Cars[1] : wagon, usual, amounts);
        }
        // Neue Ware: der uebliche Fahrplan, laden bis voll und abladen bis leer.
        string name = s.Station.Replace(suffix(s.Role), "", StringComparison.Ordinal);
        (string? fuel, IReadOnlyList<int> stacks) = fuelFor("locomotive", groups.CommonFuel, wanted);
        return new BlockTrain(name, BlockTrain.Shuttle(name + deliverSuffix, name + requestSuffix),
            groups.CommonInterrupts, "locomotive", wagon, fuel, stacks);
    }

    /// <summary>Der eingestellte Brennstoff, oder der bisherige, wenn diese Lok ihn nicht verbrennt.</summary>
    private (string? Fuel, IReadOnlyList<int> Stacks) fuelFor(string locomotive, string? usual, LocomotiveFuel wanted) {
        string? fuel = wanted.Item != null && catalog?.Burns(locomotive, wanted.Item) != false ? wanted.Item : usual;
        if(fuel == null) return (null, Array.Empty<int>());
        return (fuel, catalog?.FuelStacks(locomotive, fuel, wanted.Count) ?? new List<int> { Math.Min(wanted.Count, LocomotiveFuel.Standard) });
    }

    private static string suffix(string role) => role == BlockStation.Deliver ? deliverSuffix : requestSuffix;

    private static bool hasRole(StationLabel label, string role) =>
        role == BlockStation.Deliver ? label.Provides : label.Requests;

    private static bool isWare(StationLabel label, BlockStation s) => label.Item == s.Item && label.Type == s.Type;
}

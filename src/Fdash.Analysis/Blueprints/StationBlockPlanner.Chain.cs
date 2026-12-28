using System.Diagnostics;
using Fdash.Analysis.Blueprints.Layout;
using Fdash.Core;

namespace Fdash.Analysis.Blueprints;

/// <summary>Bloecke, die mehrere Rezepte hintereinander ausfuehren, vom Rohstoff bis zum Ziel.</summary>
public sealed partial class StationBlockPlanner {
    // Ein Splitter am Ring holt genau eine Ware heraus, mehr passen am Ende einer Linie nicht uebereinander.
    private const int mostLines = 4;
    // In einem grossen Block lohnen sich mehr, dafuer kuerzere Linien.
    private const int mostLinesLarge = 6;
    private static readonly TimeSpan chainLimit = TimeSpan.FromSeconds(30), attemptLimit = TimeSpan.FromSeconds(5);
    // So fein wird die groesste Menge gesucht.
    private const int loadSteps = 20;
    // Auf demselben Rechner laeuft meist auch der Spielserver.
    private static readonly int parallel = Math.Clamp(Environment.ProcessorCount / 3, 1, 4);

    /// <summary>Rohstoffe, aus denen ein Block das Ziel ueber mehrere Rezepte machen kann, der ergiebigste zuerst.</summary>
    public IReadOnlyList<string> ChainRaws(string target) {
        if(catalog is not { Ready: true } || catalog.Raws.Count == 0) return new List<string>();
        return new ChainSolver(catalog).RawsFor(target);
    }

    // Ein Nebenprodukt unter diesem Anteil an allem, was herauskommt, ist den Zug nicht wert.
    private const double scrapShare = 0.05;

    /// <param name="perMin">So viel vom Ziel je Minute; null = so viel, wie eine Station Rohstoff hergibt.</param>
    /// <param name="stops">Zwischenwaren, die den Block verlassen sollen, statt weiterverarbeitet zu werden.</param>
    public StationBlockPlan PlanChain(string raw, string target, double? perMin, StationBlockOptions options, IReadOnlySet<string>? stops = null,
            CancellationToken cancel = default) {
        StationBlockPlan failed(string failure, List<BlockStation>? stations = null, BlockProduction? production = null) {
            BlockProduction made = production ?? new BlockProduction();
            made.Failure = failure;
            return new StationBlockPlan { Recipe = target, Label = target, Stations = stations ?? new List<BlockStation>(), TrainDataKnown = groups.Known, Error = "no_layout", Production = made };
        }
        if(catalog is not { Ready: true }) return failed("old_mod");
        if(perMin <= 0) return failed("no_amount");
        ChainSolver solver = new ChainSolver(catalog);
        if(solver.Solve(raw, target, 1, stops) is not ChainPlan unit) return failed("no_chain");
        if(!catalog.CanBuild("arithmetic-combinator") || !catalog.CanBuild("decider-combinator")) return failed("no_circuit");

        LayoutParts parts = catalog.Parts();
        double most = parts.StationPerSecond * 0.93, perLine = Math.Min(ChainLayouter.MostPerLine(parts), most);
        double wanted = perMin == null ? most : perMin.Value / 60 / unit.TargetPerSecond;
        if(wanted > most) return failed("belt_limit", null, new BlockProduction { FailureItem = raw, Fits = (int)(most * unit.TargetPerSecond * 60) });
        int wide = Math.Clamp(options.CellsWide, 1, MaxCells), high = Math.Clamp(options.CellsHigh, 1, MaxCells);
        Stopwatch clock = Stopwatch.StartNew();
        StationBlockPlan plan = search(false);
        if(plan.Error == null || wide * high == 1 && plan.Production is { Failure: "timeout" }) return plan;
        // Jede Station nimmt den Maschinen Platz weg. Bevor gar nichts geht, wird lieber jedes Nebenprodukt vernichtet.
        StationBlockPlan burning = search(true);
        return burning.Error == null ? burning : plan;

        StationBlockPlan search(bool burn) {
            if(wide * high > 1) return searchLarge(burn);
            StationBlockPlan attempt(int lines, double each) => chain(solver.Solve(raw, target, each, stops)!, lines, burn, options, 1, 1, chainLimit, catalog, parts, cancel);
            int needed = Math.Clamp((int)Math.Ceiling(wanted / perLine - 1e-6), 1, mostLines);
            StationBlockPlan found = attempt(needed, wanted / needed);
            // Ohne Vorgabe wird der Block kleiner, bis er hineinpasst: erst weniger Linien, dann kuerzere.
            for(double part = 1; found.Error != null && perMin == null && !cancel.IsCancellationRequested && part > 0.2; part = needed > 1 ? part : part - 0.15) {
                if(needed > 1) needed--;
                found = attempt(needed, perLine * part);
            }
            return found;
        }

        // Passt eine Linie nicht in die Breite, passen vielleicht mehrere kuerzere uebereinander.
        StationBlockPlan searchLarge(bool burn) {
            StationBlockPlan found = split(1);
            if(found.Error == null || perMin != null) return found;
            // Ohne Vorgabe die groesste Menge, die noch geht: Halbieren kommt schneller hin als sich von oben heranzutasten.
            int fits = 0, over = loadSteps;
            while(over - fits > 1 && clock.Elapsed < chainLimit && !cancel.IsCancellationRequested) {
                int middle = (fits + over) / 2;
                StationBlockPlan next = split((double)middle / loadSteps);
                if(next.Error == null) {
                    fits = middle;
                    found = next;
                } else {
                    over = middle;
                    if(fits == 0) found = next;
                }
            }
            return found;

            // Dieselbe Menge auf verschieden viele Linien verteilt; je weniger Linien, desto besser.
            StationBlockPlan split(double part) {
                double amount = wanted * part;
                int fewest = Math.Max(1, (int)Math.Ceiling(amount / perLine - 1e-6)), most = Math.Max(fewest, mostLinesLarge);
                List<ChainPlan> plans = Enumerable.Range(fewest, most - fewest + 1).Select(n => solver.Solve(raw, target, amount / n, stops)!).ToList();
                StationBlockPlan?[] tried = new StationBlockPlan?[plans.Count];
                // Der zweite Durchgang ohne Nebenprodukte bekommt auch noch etwas Zeit, wenn der erste alles verbraucht hat.
                TimeSpan limit = perMin == null ? attemptLimit : chainLimit / 2;
                Parallel.For(0, plans.Count, new ParallelOptions { MaxDegreeOfParallelism = parallel }, i => {
                    if(tried.Take(i).Any(t => t is { Error: null })) return;
                    tried[i] = chain(plans[i], fewest + i, burn, options, wide, high, limit, catalog, parts, cancel);
                });
                return tried.FirstOrDefault(t => t is { Error: null }) ?? tried.FirstOrDefault(t => t?.Production?.Failure == "timeout") ?? tried.First(t => t != null)!;
            }
        }
    }

    /// <param name="burn">Nebenprodukte ohne ausdrueckliche Wahl des Benutzers vernichten statt anbieten.</param>
    private StationBlockPlan chain(ChainPlan line, int lines, bool burn, StationBlockOptions options, int wide, int high, TimeSpan limit,
            ProductionCatalog catalog, LayoutParts parts, CancellationToken cancel) {
        List<LayoutWare> wares = new List<LayoutWare>();
        List<WareFlow> flows = new List<WareFlow>();
        SiteProduction site = new SiteProduction(catalog, line.Target);
        foreach(ChainWare w in line.Outputs) {
            bool fluid = w.Type == "fluid", main = w.Name == line.Target;
            double perSecond = w.PerSecond * lines;
            List<string> modes = new List<string>();
            string? mode = null;
            if(!main) {
                modes.Add(ByproductModes.Block);
                if(drains(w, true).Any(d => fluid || d.PerSecond >= perSecond)) modes.Add(ByproductModes.Overflow);
                if(drains(w, false).Any(d => fluid || d.PerSecond >= perSecond)) modes.Add(ByproductModes.Drain);
                // Was im Netz niemand faehrt oder nur nebenbei abfaellt, braucht auch keine Station. Mit Ueberlauf bleibt der Block
                // nie an einem Nebenprodukt haengen.
                bool scrap = !fluid && w.PerSecond < scrapShare * line.Outputs.Where(o => o.Type != "fluid").Sum(o => o.PerSecond);
                bool traded = !scrap && stations.Keys.Concat(groups.Groups.SelectMany(g => g.Stations)).Select(StationNames.Parse).Any(l => l.Item == w.Name && l.Type == w.Type);
                string usual = traded && !burn && modes.Contains(ByproductModes.Overflow) ? ByproductModes.Overflow : modes.Contains(ByproductModes.Drain) ? ByproductModes.Drain : ByproductModes.Block;
                mode = options.Byproducts.TryGetValue(w.Name, out string? chosen) && modes.Contains(chosen) ? chosen : usual;
            }
            wares.Add(new LayoutWare {
                Name = w.Name, Type = w.Type, Output = true, PerMachine = perSecond, Station = mode != ByproductModes.Drain,
                Drains = mode is null or ByproductModes.Block ? new List<DrainModule>() : drains(w, mode == ByproductModes.Overflow)
            });
            flows.Add(new WareFlow {
                Item = w.Name, Type = w.Type, Role = BlockStation.Deliver, PerMin = perSecond * 60, Stations = mode == ByproductModes.Drain ? 0 : 1, Byproduct = !main, Mode = mode, Modes = modes
            });
        }
        foreach(ChainWare w in line.Inputs) {
            RecipeIo wanted = line.Steps.SelectMany(s => s.Recipe.Ingredients).First(i => i.Name == w.Name);
            bool possible = w.Type == "fluid" && site.CanMake(wanted);
            List<string> sources = possible ? new List<string> { IngredientSources.Make, IngredientSources.Station } : new List<string> { IngredientSources.Station };
            string source = options.Sources.TryGetValue(w.Name, out string? chosen) && chosen != null && sources.Contains(chosen) ? chosen : sources[0];
            bool make = source == IngredientSources.Make;
            if(make) site.Add(w.Name, w.PerSecond * lines, 1);
            wares.Add(new LayoutWare { Name = w.Name, Type = w.Type, Output = false, PerMachine = w.PerSecond * lines, Station = !make, Made = make });
            flows.Add(new WareFlow { Item = w.Name, Type = w.Type, Role = BlockStation.Request, PerMin = w.PerSecond * lines * 60, Stations = make ? 0 : 1, Source = source, Sources = sources });
        }

        BlockProduction production = new BlockProduction { Machines = line.Machines * lines, Building = line.Steps[^1].Building.Name, Flows = flows, CellsWide = wide, CellsHigh = high };
        Dictionary<string, List<double>> none = new Dictionary<string, List<double>>();
        (List<SiteMachines> made, double power) = site.Describe(1, none);
        foreach(ChainStep s in line.Steps) production.Site.Add(new SiteMachines(s.Recipe.MainProduct ?? s.Recipe.Products[0].Name, s.Recipe.Name, s.Building.Name, s.Machines * lines, s.Building.Width, s.Building.Height));
        production.Site.AddRange(made);
        production.PowerW = power + line.Steps.Sum(s => s.Building.PowerW * s.Machines) * lines;

        List<BlockStation> list = new List<BlockStation>();
        foreach(LayoutWare w in wares.Where(w => w.Station)) {
            RecipeIo? io = line.Steps.SelectMany(s => w.Output ? s.Recipe.Products : s.Recipe.Ingredients).FirstOrDefault(i => i.Name == w.Name);
            BlockStation s = new BlockStation {
                Item = w.Name, Type = w.Type, Role = w.Output ? BlockStation.Deliver : BlockStation.Request, OnSite = onSite.Contains(w.Name),
                MinTemperature = io?.MinTemperature ?? io?.Temperature, MaxTemperature = io?.MaxTemperature ?? io?.Temperature
            };
            decide(s, options);
            s.Included = true;
            s.Train = options.Trains && s.NoTrain == null;
            s.PerMin = w.PerMachine * 60;
            s.Stops = 1;
            list.Add(s);
        }
        StationBlockPlan plan(string? error, string? blueprint = null, int entities = 0) => new StationBlockPlan {
            Recipe = line.Steps[^1].Recipe.Name, Label = line.Target, Stations = list, TrainDataKnown = groups.Known, Production = production, Error = error,
            Blueprint = blueprint, Entities = entities, Trains = blueprint == null ? 0 : list.Sum(s => s.Train ? s.TrainsPerStop : 0)
        };
        if(!holds(list, high)) {
            production.Failure = "too_many_stations";
            return plan("no_layout");
        }

        StationBlockBuilder builder = new StationBlockBuilder(true, wide, high);
        BlockStation stationOf(Stop stop) => list.First(s => s.Item == stop.Ware.Name && s.Role == (stop.Ware.Output ? BlockStation.Deliver : BlockStation.Request));
        Ground prepare(IReadOnlyList<Stop> stops) {
            builder = new StationBlockBuilder(true, wide, high);
            foreach(BlockStation s in stops.Select(stationOf)) builder.Add(s, s.Train ? trainFor(s, options.Fuel) : null);
            return builder.Survey(stops);
        }
        List<PlantMachine> machines = line.Steps.Select(s => {
            CrafterProto crafter = catalog.Crafter(s.Building.Name)!;
            return new PlantMachine(s.Building.Name, crafter.Type == "furnace" ? null : s.Recipe.Name, ProductionCatalog.MachineExtra(s.Building), MachineView.All(crafter, s.Recipe));
        }).ToList();
        int special = machines.FindIndex(m => m.Views.Count == 0);
        if(special >= 0) {
            production.Failure = "special_pipes";
            production.FailureItem = line.Steps[special].Recipe.Name;
            return plan("no_layout");
        }
        ChainLayouter layouter = new ChainLayouter(new ChainRequest {
            Line = line, Lines = lines, Wares = wares, Machines = machines, Plants = site.OrdersFor(1, none), Parts = parts
        }, prepare, limit, cancel);
        LayoutResult? layout = layouter.Solve();
        production.Attempts = layouter.Attempts;
        if(layout == null) {
            production.Failure = layouter.Failure;
            return plan("no_layout");
        }
        production.Rows = layout.Rows;
        production.Rings = layout.Rings;
        production.Variant = layout.Variant;
        builder.AddProduction(layout);
        string type = line.Outputs[0].Type;
        return plan(null, BlueprintCodec.Encode(builder.Build($"Block {line.Raw} -> {line.Target}", line.Target, type)), builder.EntityCount);

        List<DrainModule> drains(ChainWare w, bool overflow) => DrainCatalog.For(w.Name, w.Type == "fluid", overflow, catalog);
    }
}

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
public sealed class StationBlockPlanner {
    private const string deliverSuffix = "[virtual-signal=signal-input]";
    private const string requestSuffix = "[virtual-signal=signal-output]";

    private readonly TrainGroupIndex groups;
    private readonly IReadOnlyDictionary<string, int> stations;
    private readonly IReadOnlySet<string> onSite;

    /// <param name="stations">Stationsname -&gt; Anzahl Haltestellen auf dieser Oberflaeche.</param>
    public StationBlockPlanner(TrainGroupIndex groups, IReadOnlyDictionary<string, int> stations, IReadOnlySet<string> onSite) {
        this.groups = groups;
        this.stations = stations;
        this.onSite = onSite;
    }

    public StationBlockPlan Plan(RecipeProto recipe, string? item, StationBlockOptions options) {
        // Reihenfolge wie in den echten Bloecken: Lieferung, Fluid-Abnahme, Item-Abnahme.
        List<BlockStation> list = new List<BlockStation>();
        string main = item ?? recipe.MainProduct ?? recipe.Products.FirstOrDefault()?.Name ?? recipe.Name;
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
        List<BlockStation> included = list.Where(s => s.Included).ToList();
        if(included.Count == 0) {
            plan.Error = "no_stations";
        } else if(included.Count > StationBlockBuilder.MaxStations) {
            plan.Error = "too_many_stations";
        } else {
            StationBlockBuilder builder = new StationBlockBuilder();
            foreach(BlockStation s in included) builder.Add(s, s.Train ? trainFor(s) : null);
            string icon = included.FirstOrDefault(s => s.Item == main)?.Type
                ?? recipe.Products.FirstOrDefault(p => p.Name == main)?.Type ?? "item";
            plan.Blueprint = BlueprintCodec.Encode(builder.Build($"Block {main}", main, icon));
            plan.Entities = builder.EntityCount;
            plan.Trains = included.Count(s => s.Train);
        }
        return plan;
    }

    // Ein Rezept kann dieselbe Ware mehrfach nennen; eine Station reicht dafuer.
    private void add(List<BlockStation> list, RecipeIo io, string role) {
        if(list.Any(s => s.Role == role && s.Item == io.Name)) return;
        list.Add(new BlockStation { Item = io.Name, Type = io.Type, Role = role, OnSite = onSite.Contains(io.Name) });
    }

    private void decide(BlockStation s, StationBlockOptions options) {
        s.Choices = choices(s);
        string standard = $"[{s.Type}={s.Item}]{suffix(s.Role)}";
        StationChoice? usual = s.Choices.FirstOrDefault(c => c.Name == standard && c.Trains > 0) ?? s.Choices.FirstOrDefault();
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

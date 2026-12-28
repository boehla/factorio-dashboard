using Fdash.Analysis.Blueprints.Layout;
using Fdash.Core;

namespace Fdash.Analysis.Blueprints;

/// <summary>Ein Rezept einer Kette und wie viele Maschinen es darauf braucht.</summary>
/// <param name="Ware">Die Zutat aus der Kette, die es verarbeitet.</param>
/// <param name="CraftsPerSecond">Durchlaeufe aller Maschinen zusammen.</param>
internal sealed record ChainStep(string Ware, RecipeProto Recipe, BuildingChoice Building, double CraftsPerSecond, int Machines) {
    /// <summary>Durchlaeufe einer Maschine unter Volllast.</summary>
    public double Each => Building.CraftsPerMin / 60;

    /// <summary>Was ein Durchlauf von diesem Produkt bringt, Produktivitaet eingerechnet.</summary>
    public double Yield(RecipeIo product) {
        double catalyst = Math.Min(product.Amount, product.IgnoredByProductivity ?? 0);
        return product.Amount + (product.Amount - catalyst) * Building.Productivity;
    }
}

/// <summary>Eine Ware der Kette und was je Sekunde davon anfaellt.</summary>
/// <param name="Inner">Entsteht in der Kette und wird darin wieder verbraucht.</param>
internal sealed record ChainWare(string Name, string Type, double PerSecond, bool Inner);

/// <summary>
/// Mehrere Rezepte hintereinander, vom Rohstoff bis zum Ziel. Reste, aus denen sich noch etwas fuers Ziel gewinnen
/// laesst, laufen zurueck in die Kette.
/// </summary>
internal sealed class ChainPlan {
    public required string Raw { get; init; }
    public required string Target { get; init; }
    public required double RawPerSecond { get; init; }
    /// <summary>In der Reihenfolge, in der das Material sie durchlaeuft.</summary>
    public required IReadOnlyList<ChainStep> Steps { get; init; }
    /// <summary>Zutaten, die nicht aus der Kette kommen, der Rohstoff zuerst.</summary>
    public required IReadOnlyList<ChainWare> Inputs { get; init; }
    /// <summary>Was uebrig bleibt, das Ziel zuerst.</summary>
    public required IReadOnlyList<ChainWare> Outputs { get; init; }
    public required IReadOnlyList<ChainWare> Inner { get; init; }
    public double TargetPerSecond => Outputs[0].PerSecond;
    public int Machines => Steps.Sum(s => s.Machines);
}

/// <summary>
/// Sucht die Rezepte zwischen Rohstoff und Ziel.
///
/// Jede Zwischenware geht in genau ein Rezept, und zwar in das, aus dem am Ende am meisten vom Ziel wird. Das
/// entscheidet eine Wertrechnung: Ein Ziel ist 1 wert, jede andere Ware so viel, wie aus ihr noch wird. Dadurch
/// kommen auch Reste in die Kette zurueck, ohne dass jemand die Schleifen aufzaehlen muss.
/// </summary>
internal sealed class ChainSolver {
    // Woraus so vieles entsteht, das ist eine Handelsware wie Kies oder Eisenoxid und keine Zwischenstufe.
    private const int mostUses = 6;
    // Mehr je Durchlauf waere keine Beigabe mehr, sondern der eigentliche Rohstoff des Rezepts.
    private const double mostExtra = 5;
    // Reserve je Stufe: Zufallsprodukte kommen in Schueben, und eine Maschine am Ring wartet auch einmal.
    private const double load = 0.9;
    private static readonly HashSet<string> disposal = new HashSet<string>(StringComparer.Ordinal) { "py-incineration", "py-venting", "py-runoff" };

    private readonly ProductionCatalog catalog;
    private readonly ILookup<string, RecipeProto> users;

    public ChainSolver(ProductionCatalog catalog) {
        this.catalog = catalog;
        users = catalog.Recipes.Values.Where(r => !r.Hidden && !RecipeIndex.IsDisposal(r) && r.Products.Count > 0)
            .SelectMany(r => r.Ingredients.Select(i => i.Name).Distinct().Select(n => (Name: n, Recipe: r)))
            .ToLookup(x => x.Name, x => x.Recipe, StringComparer.Ordinal);
    }

    /// <summary>Rohstoffe, aus denen das Ziel ueber mindestens zwei Rezepte entsteht, der ergiebigste zuerst.</summary>
    public List<string> RawsFor(string target) {
        List<(string Raw, double Yield)> found = new List<(string, double)>();
        foreach(string raw in catalog.Raws.Distinct()) {
            if(raw == target || !reachable(raw, target).Contains(target)) continue;
            if(Solve(raw, target, 1) is ChainPlan { Steps.Count: > 1 } plan && plan.Steps.All(s => MachineView.All(catalog.Crafter(s.Building.Name)!, s.Recipe).Count > 0)) found.Add((raw, plan.TargetPerSecond));
        }
        // Ueber Umwege wird aus fast jedem Erz ein wenig von allem; das ist nicht gemeint.
        double best = found.Select(f => f.Yield).DefaultIfEmpty(0).Max();
        return found.Where(f => f.Yield > best / 3).OrderByDescending(f => f.Yield).Select(f => f.Raw).ToList();
    }

    /// <param name="stops">Waren, die nicht weiterverarbeitet werden, sondern den Block verlassen.</param>
    /// <returns>Null, wenn kein Weg zum Ziel fuehrt.</returns>
    public ChainPlan? Solve(string raw, string target, double rawPerSecond, IReadOnlySet<string>? stops = null) {
        Dictionary<string, RecipeProto> choice = choose(raw, target, stops);
        if(!choice.ContainsKey(raw)) return null;

        Dictionary<string, BuildingChoice> buildings = choice.ToDictionary(c => c.Key, c => building(c.Value)!, StringComparer.Ordinal);
        Dictionary<string, double> total = new Dictionary<string, double>(StringComparer.Ordinal), outside = new Dictionary<string, double>(StringComparer.Ordinal);
        Dictionary<string, double> crafts = new Dictionary<string, double>(StringComparer.Ordinal);
        Dictionary<string, string> types = new Dictionary<string, string>(StringComparer.Ordinal) { [raw] = "item" };
        Dictionary<string, double> wave = new Dictionary<string, double>(StringComparer.Ordinal) { [raw] = rawPerSecond };
        // Welle fuer Welle durch die Kette; was im Kreis laeuft, wird mit jeder Runde weniger.
        for(int round = 0; round < 500 && wave.Values.Any(v => v > rawPerSecond * 1e-9); round++) {
            Dictionary<string, double> next = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach((string ware, double amount) in wave) {
                total[ware] = total.GetValueOrDefault(ware) + amount;
                if(!choice.TryGetValue(ware, out RecipeProto? r)) continue;
                double runs = amount / amountOf(r, ware);
                crafts[ware] = crafts.GetValueOrDefault(ware) + runs;
                ChainStep step = new ChainStep(ware, r, buildings[ware], 0, 0);
                foreach(RecipeIo i in r.Ingredients) {
                    types[i.Name] = i.Type;
                    if(i.Name != ware) outside[i.Name] = outside.GetValueOrDefault(i.Name) + i.Amount * runs;
                }
                foreach(RecipeIo p in r.Products) {
                    types[p.Name] = p.Type;
                    next[p.Name] = next.GetValueOrDefault(p.Name) + step.Yield(p) * runs;
                }
            }
            wave = next;
        }

        // Ein Ziel, das selbst Zutat eines Umwegs ist, bleibt im Kreis haengen.
        if(total.GetValueOrDefault(target) <= 0 || choice.Keys.Any(w => !crafts.ContainsKey(w))) return null;
        List<ChainStep> steps = order(raw, choice).Select(w => {
            double runs = crafts[w];
            return new ChainStep(w, choice[w], buildings[w], runs, Math.Max(1, (int)Math.Ceiling(runs / (buildings[w].CraftsPerMin / 60 * load) - 1e-6)));
        }).ToList();
        ChainWare entry(string name, double amount, bool inner) => new ChainWare(name, types[name], amount, inner);
        return new ChainPlan {
            Raw = raw, Target = target, RawPerSecond = rawPerSecond, Steps = steps,
            Inputs = outside.OrderBy(o => types[o.Key] != "fluid").ThenBy(o => o.Key, StringComparer.Ordinal).Select(o => entry(o.Key, o.Value, false)).Prepend(entry(raw, rawPerSecond, false)).ToList(),
            Outputs = total.Where(t => t.Key != raw && !choice.ContainsKey(t.Key)).OrderByDescending(t => t.Key == target).ThenByDescending(t => t.Value)
                .Select(t => entry(t.Key, t.Value, false)).ToList(),
            Inner = total.Where(t => t.Key != raw && choice.ContainsKey(t.Key)).Select(t => entry(t.Key, t.Value, true)).ToList()
        };
    }

    /// <summary>Das Rezept je Ware der Kette; ohne den Rohstoff darin gibt es keinen Weg.</summary>
    private Dictionary<string, RecipeProto> choose(string raw, string target, IReadOnlySet<string>? stops) {
        List<string> wares = reachable(raw, target);
        Dictionary<string, List<RecipeProto>> edges = wares.Where(w => w != target && stops?.Contains(w) != true).ToDictionary(w => w, edgesOf, StringComparer.Ordinal);
        Dictionary<string, double> worth = new Dictionary<string, double>(StringComparer.Ordinal) { [target] = 1 };
        double worthOf(RecipeProto r, string ware) => r.Products.Sum(p => p.Amount * worth.GetValueOrDefault(p.Name)) / amountOf(r, ware) * effort(r, ware);
        for(int round = 0; round < 200; round++) {
            double change = 0;
            foreach((string ware, List<RecipeProto> list) in edges) {
                double value = list.Count == 0 ? 0 : list.Max(r => worthOf(r, ware)), before = worth.GetValueOrDefault(ware);
                worth[ware] = value;
                change = Math.Max(change, Math.Abs(value - before) / Math.Max(1e-9, value));
            }
            if(change < 1e-9) break;
        }

        Dictionary<string, RecipeProto> choice = new Dictionary<string, RecipeProto>(StringComparer.Ordinal);
        Queue<string> open = new Queue<string>(new[] { raw });
        while(open.TryDequeue(out string? ware)) {
            if(choice.ContainsKey(ware) || worth.GetValueOrDefault(ware) <= 0 || !edges.TryGetValue(ware, out List<RecipeProto>? list) || list.Count == 0) continue;
            RecipeProto best = list.OrderByDescending(r => worthOf(r, ware)).ThenBy(r => r.Name, StringComparer.Ordinal).First();
            choice[ware] = best;
            foreach(RecipeIo p in best.Products) open.Enqueue(p.Name);
        }
        return choice;
    }

    /// <summary>Abschlag fuer Zutaten, die erst herangeschafft werden muessen; ein wenig mehr Ausbeute ist eine neue Lieferkette nicht wert.</summary>
    private double effort(RecipeProto r, string ware) => r.Ingredients.Where(i => i.Name != ware)
        .Aggregate(1.0, (e, i) => e * (i.Name == "water" ? 1 : catalog.Suppliers(i.Name) > 0 ? 0.95 : 0.75));

    private List<string> reachable(string raw, string? target) {
        List<string> found = new List<string> { raw };
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal) { raw };
        for(int i = 0; i < found.Count && found.Count < 400; i++) {
            if(found[i] == target || found[i] != raw && common(found[i])) continue;
            foreach(RecipeProto r in edgesOf(found[i])) foreach(RecipeIo p in r.Products) if(seen.Add(p.Name)) found.Add(p.Name);
        }
        return found;
    }

    private bool common(string ware) => users[ware].Where(r => !craftedByHand(r)).Select(r => r.MainProduct ?? r.Products[0].Name).Distinct().Count() > mostUses;

    // Rezepte fuer Gebaeude und Bauteile sagen nichts darueber, ob eine Ware eine Zwischenstufe ist.
    private static bool craftedByHand(RecipeProto r) => r.Category is "crafting" or "advanced-crafting" or "crafting-with-fluid";

    /// <summary>Rezepte, die diese Ware als Hauptzutat verarbeiten koennen.</summary>
    private List<RecipeProto> edgesOf(string ware) => users[ware].Where(r => {
        if(craftedByHand(r) || disposal.Contains(r.Category ?? "") || !catalog.Unlocked(r.Name)) return false;
        if(r.Products.Any(p => p.Name == ware)) return false;
        List<RecipeIo> extra = r.Ingredients.Where(i => i.Name != ware && i.Type != "fluid").ToList();
        // Tier- und Pflanzenrezepte und Legierungen nehmen Erz nur nebenbei.
        return extra.Count <= 1 && extra.All(i => i.Amount <= mostExtra) && building(r) != null;
    }).ToList();

    private readonly Dictionary<string, BuildingChoice?> known = new Dictionary<string, BuildingChoice?>(StringComparer.Ordinal);

    /// <summary>Das kleinste baubare Gebaeude, das nur Strom braucht.</summary>
    private BuildingChoice? building(RecipeProto r) {
        if(known.TryGetValue(r.Name, out BuildingChoice? found)) return found;
        return known[r.Name] = catalog.BuildingsFor(r).FirstOrDefault(b => b.Buildable && b.Energy is "electric" or "void" && b.Module == null);
    }

    private static double amountOf(RecipeProto r, string ware) => r.Ingredients.Where(i => i.Name == ware).Sum(i => i.Amount);

    /// <summary>Lieferant vor Verbraucher, soweit es ohne Kreis geht; Ruecklaeufe zaehlen nicht.</summary>
    private static List<string> order(string raw, Dictionary<string, RecipeProto> choice) {
        List<string> done = new List<string>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        void visit(string ware) {
            if(!choice.TryGetValue(ware, out RecipeProto? r) || !seen.Add(ware)) return;
            // Das Nebenprodukt zuerst besuchen, dann steht seine Aufbereitung in der umgekehrten Reihenfolge hinter dem Hauptweg.
            foreach(RecipeIo p in r.Products) visit(p.Name);
            done.Insert(0, ware);
        }
        visit(raw);
        return done;
    }
}

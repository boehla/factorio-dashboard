using Fdash.Analysis.Blueprints.Layout;
using Fdash.Core;

namespace Fdash.Analysis.Blueprints;

/// <summary>Woher eine Zutat kommt.</summary>
public static class IngredientSources {
    /// <summary>Ein Zug bringt sie.</summary>
    public const string Station = "station";
    /// <summary>Der Block stellt sie selbst her, siehe <see cref="SiteProduction"/>.</summary>
    public const string Make = "make";
    /// <summary>Nur Fluids: Das Rohr bleibt offen, der Benutzer schliesst selbst etwas an.</summary>
    public const string Open = "open";
    /// <summary>Nur als Vorgabe: Niemand liefert sie bisher, also am liebsten selbst herstellen.</summary>
    internal const string Unsupplied = "unsupplied";
}

/// <summary>Maschinen, die im Block eine Zutat herstellen.</summary>
public sealed record SiteMachines(string Item, string Recipe, string Building, int Count, int Width, int Height);

/// <summary>
/// Vorrat, mit dem eine Rueckkopplung anlaeuft: So viel vom Produkt liegt als Bestellung in jedem dieser Gebaeude,
/// und Bauroboter bringen es wie die Module.
/// </summary>
public sealed record StarterStock(string Item, string Building, int Each, int Buildings);

/// <summary>
/// Stellt Zutaten im Block her, statt sie mit dem Zug zu holen.
///
/// Das geht mit Waren, die sich aus nichts gewinnen lassen, direkt (Wasser, Vakuum) oder ueber wenige Schritte
/// (Schlamm aus Erde und Wasser), und mit solchen, die aus dem Produkt selbst entstehen: Schwamm-Setzlinge macht
/// man aus Schwamm. Jeder Schritt wird zu einer <see cref="Plant"/>, die irgendwo im Block stehen kann.
/// </summary>
internal sealed class SiteProduction {
    // Laenger wird es unuebersichtlich, und der Platz fehlt dann den eigentlichen Maschinen.
    private const int maxSteps = 4;
    // Reserve, damit die Anlagen dem Bedarf nicht dauernd hinterherlaufen. Eine Rueckkopplung wuechse ohne sie nie bis
    // zur letzten Maschine; ihr Ueberschuss fuellt danach noch lange den Belt, solange fehlt er an der Station.
    private const double margin = 1.05;

    private readonly ProductionCatalog catalog;
    private readonly LayoutParts parts;
    private readonly string product;
    private readonly Dictionary<(string, int), Step?> known = new Dictionary<(string, int), Step?>();
    private readonly Dictionary<string, Step> steps = new Dictionary<string, Step>(StringComparer.Ordinal);
    private readonly Dictionary<string, double> demand = new Dictionary<string, double>(StringComparer.Ordinal);
    private int stock;
    private readonly Dictionary<(string, int), List<Plant>> shapes = new Dictionary<(string, int), List<Plant>>();

    /// <summary>Ein Rezept fuer genau eine Ware.</summary>
    /// <param name="Feeder">Macht die Item-Zutat und steht direkt daneben.</param>
    /// <param name="Feedback">Braucht das Produkt des Blocks.</param>
    private sealed record Step(string Ware, bool Fluid, RecipeProto Recipe, BuildingChoice Building, PlantMachine Machine, Step? Feeder, bool Feedback,
        IReadOnlyList<Step> Sources) {
        /// <summary>Was eine Maschine unter Volllast macht.</summary>
        public double PerSecond => Recipe.Products[0].Amount * (1 + Building.Productivity) * Building.CraftsPerMin / 60;
        /// <summary>Alle Rezepte, die es bis zur Ware braucht.</summary>
        public int Length => 1 + (Feeder?.Length ?? 0) + Sources.Sum(s => s.Length);
        public double Area => Building.Width * Building.Height / PerSecond;
    }

    /// <param name="product">Das Produkt des Blocks; daraus duerfen die Schritte sich bedienen, wenn es kein Fluid ist.</param>
    public SiteProduction(ProductionCatalog catalog, string product) {
        this.catalog = catalog;
        this.product = product;
        parts = catalog.Parts();
    }

    /// <summary>Ob der Block diese Zutat selbst herstellen kann.</summary>
    public bool CanMake(RecipeIo ware) => ware.Name != product && route(ware.Name, maxSteps) is Step s && warm(s, ware);

    /// <summary>Der Block soll diese Zutat herstellen.</summary>
    /// <param name="perMachine">Bedarf je Sekunde einer Maschine des Hauptrezepts.</param>
    /// <param name="perCraft">So viel braucht sie fuer einen Durchgang.</param>
    public void Add(string ware, double perMachine, double perCraft) {
        demand[ware] = demand.GetValueOrDefault(ware) + perMachine;
        Step step = route(ware, maxSteps)!;
        collect(step);
        if(!step.Feedback) return;
        // Genug, dass jede Maschine des Hauptrezepts einmal arbeiten kann; danach vermehrt es sich von selbst.
        double served = step.PerSecond / demand[ware];
        stock = Math.Max(1, (int)Math.Ceiling(itemsFor(step, served * perCraft) - 1e-6));
        shapes.Clear();
    }

    /// <summary>Der Vorrat zum Anfahren, null ohne Rueckkopplung.</summary>
    public StarterStock? StarterFor(int machines) => loads(machines).Where(l => l.Step.Feedback)
        .Select(l => new StarterStock(product, l.Step.Building.Name, stock, countFor(l.Step, l.PerSecond))).FirstOrDefault();

    public bool Any => steps.Count > 0;
    /// <summary>Die Zutat, fuer die etwas vom Produkt zurueckgeht; null, wenn keine.</summary>
    public string? Feedback => steps.Values.FirstOrDefault(s => s.Feedback)?.Ware;

    private void collect(Step step) {
        // Der Zubringer einer Maschine steht in derselben Anlage.
        steps.TryAdd(step.Ware, step);
        foreach(Step s in step.Sources) collect(s);
        if(step.Feeder != null) foreach(Step s in step.Feeder.Sources) collect(s);
    }

    /// <summary>Der kuerzeste Weg zu einer Ware, bei gleicher Laenge der mit den kleinsten Gebaeuden.</summary>
    private Step? route(string ware, int length) {
        if(length <= 0) return null;
        if(known.TryGetValue((ware, length), out Step? found)) return found;
        Step? best = null;
        foreach(RecipeProto r in catalog.RecipesFor(ware)) {
            if(r.Hidden || r.Products.Count != 1 || r.Products[0].Amount <= 0 || !catalog.Unlocked(r.Name)) continue;
            Step? step = this.step(ware, r, length);
            if(step == null || step.Length > length) continue;
            if(best == null || (step.Length, step.Area).CompareTo((best.Length, best.Area)) < 0) best = step;
        }
        known[(ware, length)] = best;
        return best;
    }

    private Step? step(string ware, RecipeProto recipe, int length) {
        bool fluid = recipe.Products[0].Type == "fluid";
        List<RecipeIo> items = recipe.Ingredients.Where(i => i.Type != "fluid").ToList();
        if(items.Count > 1 || recipe.Ingredients.Any(i => i.Name == ware)) return null;
        bool feedback = items.Count == 1 && items[0].Name == product;
        if(recipe.Ingredients.Any(i => i.Name == product && !(feedback && i == items[0]))) return null;
        // Ein Item direkt weiterreichen geht nur zu einer Maschine, die ein Fluid macht: Sie braucht sonst keinen Belt.
        if(items.Count == 1 && feedback == fluid) return null;

        List<Step> sources = new List<Step>();
        foreach(RecipeIo i in recipe.Ingredients.Where(i => i.Type == "fluid")) {
            Step? source = route(i.Name, length - 1);
            if(source == null || !warm(source, i)) return null;
            sources.Add(source);
        }
        Step? feeder = null;
        if(items.Count == 1 && !feedback) {
            feeder = route(items[0].Name, length - 1);
            if(feeder == null || feeder.Feedback || feeder.Feeder != null) return null;
        }
        BuildingChoice? building = catalog.BuildingsFor(recipe).FirstOrDefault(b => b.Buildable && b.Energy is "electric" or "void");
        if(building == null) return null;
        CrafterProto crafter = catalog.Crafter(building.Name)!;
        List<MachineView> views = MachineView.All(crafter, recipe);
        if(views.Count == 0) return null;
        PlantMachine machine = new PlantMachine(building.Name, crafter.Type == "furnace" ? null : recipe.Name, ProductionCatalog.MachineExtra(building), views);
        Step made = new Step(ware, fluid, recipe, building, machine, feeder, feedback, sources);
        return shape(made, 2).Count > 0 ? made : null;
    }

    /// <summary>Ob das Fluid so warm herauskommt, wie es gebraucht wird.</summary>
    private static bool warm(Step step, RecipeIo wanted) {
        double degrees = step.Recipe.Products[0].Temperature ?? 15;
        return degrees >= (wanted.MinTemperature ?? wanted.Temperature ?? degrees) && degrees <= (wanted.MaxTemperature ?? wanted.Temperature ?? degrees);
    }

    /// <summary>Anlagen fuer einen Schritt; <paramref name="machines"/> gilt nur fuer Items, die eine gemeinsame Bank bekommen.</summary>
    private List<Plant> shape(Step step, int machines) {
        if(shapes.TryGetValue((step.Ware + "|" + step.Recipe.Name, step.Fluid ? 0 : machines), out List<Plant>? list)) return list;
        if(step.Feeder != null) {
            (InserterKind hand, int hands) = this.hands(step);
            list = PlantSketch.Pair(parts, step.Feeder.Machine, step.Machine, hand.Name, hands);
        } else if(step.Fluid) {
            list = PlantSketch.Alone(parts, step.Machine);
        } else {
            (InserterKind hand, int hands) = this.hands(step);
            PlantMachine machine = step.Feedback && stock > 0
                ? step.Machine with { Extra = ProductionCatalog.WithStock(step.Machine.Extra, product, stock) } : step.Machine;
            list = PlantSketch.Bank(parts, machine, machines, step.Feedback ? product : null, step.Ware, hand.Name, hands);
        }
        shapes[(step.Ware + "|" + step.Recipe.Name, step.Fluid ? 0 : machines)] = list;
        return list;
    }

    /// <summary>Was der Zubringer schafft und die Maschine braucht, das Kleinere von beidem.</summary>
    private static double passed(Step step) => Math.Min(step.Feeder!.PerSecond, itemsFor(step, step.PerSecond));

    private (InserterKind Kind, int Count) hands(Step step) {
        // Neben einer Rueckkopplung ist nur fuer einen einfachen Platz.
        if(step.Feedback) return (parts.Inserter, 1);
        double load = step.Feeder == null ? step.PerSecond : passed(step);
        // Von Maschine zu Maschine geht es etwas schneller als vom Belt, knapp soll es trotzdem nicht sein.
        int count(InserterKind k) => Math.Max(1, (int)Math.Ceiling(load / (k.PerSecond * 0.95) - 1e-6));
        return parts.FastInserter != null && count(parts.Inserter) > 1 ? (parts.FastInserter, count(parts.FastInserter)) : (parts.Inserter, count(parts.Inserter));
    }

    /// <summary>Was die Inserter einer Maschine der Bank auf den Belt legen.</summary>
    private double handing(Step step) {
        (InserterKind kind, int count) = hands(step);
        return kind.PerSecond * count;
    }

    private static double itemsFor(Step step, double perSecond) =>
        step.Recipe.Ingredients.First(i => i.Type != "fluid").Amount * perSecond / step.Recipe.Products[0].Amount / (1 + step.Building.Productivity);

    /// <summary>Was eine Anlage des Schritts schafft; bei Items eine Maschine der Bank.</summary>
    private double capacity(Step step) =>
        step.Feeder == null ? step.Fluid ? step.PerSecond : Math.Min(step.PerSecond, handing(step)) : step.PerSecond * Math.Min(1, passed(step) / itemsFor(step, step.PerSecond));

    /// <summary>Bedarf aller Schritte, wenn das Hauptrezept auf so vielen Maschinen laeuft; Verbraucher vor ihren Lieferanten.</summary>
    private List<(Step Step, double PerSecond)> loads(int machines) {
        Dictionary<string, double> need = demand.ToDictionary(d => d.Key, d => d.Value * machines, StringComparer.Ordinal);
        List<(Step, double)> list = new List<(Step, double)>();
        List<Step> open = steps.Values.ToList();
        void take(Step s, double perSecond) {
            foreach(RecipeIo i in s.Recipe.Ingredients.Where(i => i.Type == "fluid")) {
                need[i.Name] = need.GetValueOrDefault(i.Name) + i.Amount * perSecond / s.Recipe.Products[0].Amount / (1 + s.Building.Productivity);
            }
        }
        IEnumerable<Step> parts(Step s) => s.Feeder == null ? new[] { s } : new[] { s, s.Feeder };
        while(open.Count > 0) {
            Step next = open.First(s => !open.Any(o => o != s && parts(o).Any(p => p.Recipe.Ingredients.Any(i => i.Name == s.Ware))));
            open.Remove(next);
            double load = need.GetValueOrDefault(next.Ware);
            take(next, load);
            if(next.Feeder != null) take(next.Feeder, itemsFor(next, load));
            list.Add((next, load));
        }
        return list;
    }

    /// <summary>Anlagen fuer so viele Maschinen des Hauptrezepts, die groessten zuerst.</summary>
    /// <param name="shares">Siehe <see cref="LayoutResult.Shares"/>.</param>
    public List<PlantOrder> OrdersFor(int machines, IReadOnlyDictionary<string, List<double>> shares) {
        List<PlantOrder> orders = new List<PlantOrder>();
        lock(shapes) {
            foreach((Step step, double load) in loads(machines)) {
                List<int> counts = countsFor(step, load, shares);
                if(step.Fluid) orders.Add(new PlantOrder(step.Ware, shape(step, 0), counts[0]));
                else orders.AddRange(counts.Select((n, i) => new PlantOrder(step.Ware, shape(step, n), 1, i)));
            }
        }
        return orders.OrderByDescending(o => o.Shapes[0].Width * o.Shapes[0].Height).ToList();
    }

    private int countFor(Step step, double load) => Math.Max(1, (int)Math.Ceiling(load * margin / capacity(step) - 1e-6));

    /// <summary>Maschinen je Anlage; Fluids kommen alle in dasselbe Rohrnetz und zaehlen als eine.</summary>
    private List<int> countsFor(Step step, double load, IReadOnlyDictionary<string, List<double>> shares) =>
        !step.Fluid && shares.TryGetValue(step.Ware, out List<double>? each) ? each.Select(l => countFor(step, l)).ToList() : new List<int> { countFor(step, load) };

    /// <summary>So viele Maschinen je Ware genuegen fuer diese Zahl des Hauptrezepts; Zubringer zaehlen nicht extra.</summary>
    /// <param name="shares">Was hier steht, haengt an bestimmten Reihen und fehlt deshalb im Ergebnis.</param>
    public Dictionary<string, int> CountsFor(int machines, IReadOnlyDictionary<string, List<double>> shares) =>
        loads(machines).Where(l => !shares.ContainsKey(l.Step.Ware)).ToDictionary(l => l.Step.Ware, l => countFor(l.Step, l.PerSecond), StringComparer.Ordinal);

    /// <summary>So viel vom Produkt geht je Sekunde in die Rueckkopplung.</summary>
    public double FeedbackFor(int machines) => loads(machines).Where(l => l.Step.Feedback).Sum(l => itemsFor(l.Step, l.PerSecond));

    public (List<SiteMachines> Machines, double PowerW) Describe(int machines, IReadOnlyDictionary<string, List<double>> shares) {
        List<SiteMachines> list = new List<SiteMachines>();
        double power = 0;
        foreach((Step step, double load) in loads(machines)) {
            int count = countsFor(step, load, shares).Sum();
            foreach(Step s in step.Feeder == null ? new[] { step } : new[] { step, step.Feeder }) {
                list.Add(new SiteMachines(s.Ware, s.Recipe.Name, s.Building.Name, count, s.Building.Width, s.Building.Height));
                power += s.Building.PowerW * count;
            }
        }
        return (list, power);
    }

    /// <summary>
    /// Fuer den <see cref="BlockLayouter"/>, der nur Anlagen mit einem einzigen Rohr kennt: die Pumpen je Ware, oder
    /// null, wenn mehr noetig ist.
    /// </summary>
    public IReadOnlyDictionary<string, DrainModule>? Simple() {
        if(steps.Values.Any(s => !s.Fluid || s.Recipe.Ingredients.Count > 0)) return null;
        Dictionary<string, DrainModule> map = new Dictionary<string, DrainModule>(StringComparer.Ordinal);
        foreach(Step s in steps.Values) {
            Plant p = shape(s, 0)[0];
            Crossing port = p.Pipes[0].At[0];
            map[s.Ware] = new DrainModule(s.Building.Name, p.Width, p.Height, capacity(s) / margin, port.At, port.Dir, p.Entities, new List<LayoutWire>());
        }
        return map;
    }
}

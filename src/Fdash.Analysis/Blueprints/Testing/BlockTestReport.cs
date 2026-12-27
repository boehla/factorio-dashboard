using System.Text.Json;

namespace Fdash.Analysis.Blueprints.Testing;

/// <summary>Eine Ware, die im Test in den Block hinein- oder herausging.</summary>
/// <param name="Planned">Menge laut Planner; null, wenn er dazu nichts sagt.</param>
/// <param name="Actual">Was der Block wirklich verbraucht oder hergestellt hat, ohne das Fuellen der Puffer.</param>
/// <param name="Moved">Was an den Stationen aus- oder eingeladen wurde.</param>
/// <param name="Short">Ein Produkt, von dem deutlich weniger entsteht als geplant.</param>
public sealed record BlockTestFlow(string Item, string Type, double? Planned, double Actual, double Moved, bool Short);

/// <summary>Maschinen, die aus demselben Grund zu wenig schaffen.</summary>
/// <param name="Load">Leistung gegen den Plan, 0 bis 1.</param>
/// <param name="Status">Woran sie die meiste Zeit haengen, ein Name aus defines.entity_status.</param>
/// <param name="Share">Anteil der Zeit in diesem Zustand.</param>
/// <param name="Missing">Zutaten, die dabei am haeufigsten gefehlt haben.</param>
public sealed record BlockTestCause(int Count, double Load, string Status, double Share, List<string> Missing, double X, double Y);

/// <param name="Code">
/// script | import | unbuilt | collision | module | station | wagon | power | foreign | not_delivered, siehe block-test.lua.
/// </param>
public sealed record BlockTestProblem(string Code, string Name, string Detail, int Count, double? X, double? Y);

/// <summary>Was ein Testlauf ergeben hat.</summary>
public sealed class BlockTestReport {
    /// <summary>Unter diesem Anteil des Plans gilt eine Maschine als zu langsam.</summary>
    private const double goodEnough = 0.95;

    /// <summary>
    /// ok | filling | slow | idle | problems. Bei filling laufen die Maschinen wie geplant, aber ein Teil des Produkts geht noch
    /// in den Vorrat aus <see cref="Filling"/>.
    /// </summary>
    public string Verdict { get; private set; } = "ok";
    /// <summary>warmup | measure | done</summary>
    public string Phase { get; private init; } = "";
    /// <summary>So lange wurde gemessen, in Spielminuten.</summary>
    public double Minutes { get; private init; }
    public double TotalMinutes { get; private init; }
    /// <summary>Maschinen mit dem Rezept des Blocks.</summary>
    public int Machines { get; private set; }
    /// <summary>Davon haben waehrend der Messung gearbeitet.</summary>
    public int Working { get; private set; }
    /// <summary>Davon arbeiten genau jetzt.</summary>
    public int WorkingNow { get; private set; }
    /// <summary>Leistung aller Maschinen gegen den Plan, 1 = wie berechnet.</summary>
    public double Load { get; private set; }
    /// <summary>Maschinen, die im Block eine Zutat herstellen.</summary>
    public int SiteMachines { get; private set; }
    public int SiteWorking { get; private set; }
    public List<BlockTestCause> Causes { get; } = new List<BlockTestCause>();
    public List<BlockTestFlow> Inputs { get; } = new List<BlockTestFlow>();
    public List<BlockTestFlow> Outputs { get; } = new List<BlockTestFlow>();
    /// <summary>
    /// Zutaten, die der Block selbst herstellt und von denen er gerade noch Vorrat anlegt. Entstehen sie aus dem Produkt, kommt
    /// so lange weniger davon heraus, und das kann eine halbe Stunde dauern.
    /// </summary>
    public List<string> Filling { get; } = new List<string>();
    public List<BlockTestProblem> Problems { get; } = new List<BlockTestProblem>();

    /// <summary>Wertet aus, was block-test.lua geschrieben hat.</summary>
    public static BlockTestReport Read(StationBlockPlan plan, JsonElement raw) {
        BlockTestReport report = new BlockTestReport { Phase = Json.Str(raw, "phase"), Minutes = Json.Num(raw, "minutes"), TotalMinutes = Json.Num(raw, "totalMinutes") };
        report.readProblems(raw);
        report.readMachines(plan, raw);
        report.readFlows(plan, raw);
        bool little = report.Outputs.Any(f => f.Short);
        report.Verdict = report.Problems.Count > 0 ? "problems" : report.Working == 0 ? "idle" : report.Load < goodEnough || report.Causes.Count > 0 ? "slow"
            : !little ? "ok" : report.Filling.Count > 0 ? "filling" : "slow";
        return report;
    }

    private void readProblems(JsonElement raw) {
        foreach(IGrouping<(string, string, string), JsonElement> g in Json.Array(raw, "problems")
                .GroupBy(p => (Json.Str(p, "code"), Json.Str(p, "name"), Json.Str(p, "detail")))) {
            JsonElement first = g.First();
            Problems.Add(new BlockTestProblem(g.Key.Item1, g.Key.Item2, g.Key.Item3, g.Count(), Json.NumOrNull(first, "x"), Json.NumOrNull(first, "y")));
        }
    }

    private void readMachines(StationBlockPlan plan, JsonElement raw) {
        double wanted = plan.Production == null ? 0 : BlockTestJob.CraftsPerMinute(plan.Production) * Minutes, crafts = 0;
        List<(double Load, string Status, double Share, List<string> Missing, double X, double Y)> slow = new List<(double, string, double, List<string>, double, double)>();
        foreach(JsonElement m in Json.Array(raw, "machines")) {
            double done = Json.Num(m, "crafts");
            if(!Json.Bool(m, "main")) {
                // Eine Entsorgung fuer den Ueberlauf steht still, solange der Zug kommt. Das ist kein Mangel.
                if(plan.Production?.Site.Any(s => s.Recipe == Json.Str(m, "recipe")) != true) continue;
                SiteMachines++;
                if(done > 0) SiteWorking++;
                continue;
            }
            Machines++;
            crafts += done;
            if(done > 0) Working++;
            if(Json.Str(m, "last") == "working") WorkingNow++;
            // Bei wenigen Durchlaeufen faellt schon ins Gewicht, wann im Durchlauf die Messung endet.
            if(wanted <= 0 || done >= wanted * goodEnough - 0.15) continue;
            double samples = Math.Max(1, Json.Num(m, "samples"));
            KeyValuePair<string, double> reason = Json.NumMap(m, "status").Where(s => s.Key != "working").OrderByDescending(s => s.Value).FirstOrDefault();
            List<string> missing = reason.Key == null || !reason.Key.Contains("ingredient") ? new List<string>()
                : Json.NumMap(m, "missing").OrderByDescending(s => s.Value).Where(s => s.Value > samples * 0.05).Take(3).Select(s => s.Key).ToList();
            slow.Add((done / wanted, reason.Key ?? "", reason.Value / samples, missing, Json.Num(m, "x"), Json.Num(m, "y")));
        }
        if(wanted > 0 && Machines > 0) Load = crafts / wanted / Machines;
        Causes.AddRange(slow.GroupBy(s => (s.Status, string.Join(",", s.Missing))).Select(g => {
            (double load, string status, double share, List<string> missing, double x, double y) = g.OrderBy(s => s.Load).First();
            return new BlockTestCause(g.Count(), g.Average(s => s.Load), status, g.Average(s => s.Share), missing, x, y);
        }).OrderByDescending(c => c.Count));
    }

    private void readFlows(StationBlockPlan plan, JsonElement raw) {
        if(Minutes <= 0) return;
        Dictionary<string, double> stock = Json.NumMap(raw, "stock");
        Filling.AddRange((plan.Production?.Flows ?? new List<WareFlow>()).Where(f => f.Source == IngredientSources.Make
            && stock.GetValueOrDefault(f.Item) > f.PerMin * Minutes * 0.1).Select(f => f.Item));
        foreach(var g in Json.Array(raw, "stations").GroupBy(s => (Item: Json.Str(s, "item"), Type: Json.Str(s, "type"), Role: Json.Str(s, "role")))) {
            bool output = g.Key.Role == BlockStation.Deliver;
            double moved = g.Sum(s => Json.Num(s, "amount")), stored = stock.GetValueOrDefault(g.Key.Item);
            double? planned = plan.Production?.Flows.FirstOrDefault(f => f.Item == g.Key.Item && f.Role == g.Key.Role)?.PerMin;
            // Vorrat, der im Block waechst, ist hergestellt, aber noch nicht verladen; bei einer Zutat verladen, aber noch nicht verbraucht.
            double actual = Math.Max(0, output ? moved + stored : moved - stored);
            bool little = output && planned != null && actual < (planned * 0.9 - slack(plan.Production!, planned.Value)) * Minutes;
            (output ? Outputs : Inputs).Add(new BlockTestFlow(g.Key.Item, g.Key.Type, planned, actual / Minutes, moved / Minutes, little));
            if(output && moved <= 0 && planned * Minutes > 3 && Phase != "warmup") {
                Problems.Add(new BlockTestProblem("not_delivered", g.Key.Item, "", 1, null, null));
            }
        }
    }

    /// <summary>
    /// So viel je Minute kann am Zeitpunkt der Messung liegen: ein Durchlauf je Maschine, und bei Produkten mit einer
    /// Wahrscheinlichkeit der Zufall.
    /// </summary>
    private double slack(BlockProduction production, double planned) {
        double perCraft = planned / Math.Max(1e-9, BlockTestJob.CraftsPerMinute(production) * production.Machines);
        double chance = Math.Abs(perCraft - Math.Round(perCraft)) > 1e-6 ? 2 * Math.Sqrt(planned * Minutes) : 0;
        return (Filling.Count > 0 ? 0 : perCraft * production.Machines + chance) / Minutes;
    }
}

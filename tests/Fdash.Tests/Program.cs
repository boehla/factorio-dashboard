using System.Text.Json;
using System.Text.Json.Nodes;
using Fdash.Analysis;
using Fdash.Analysis.Blueprints;
using Fdash.Analysis.Blueprints.Testing;
using Fdash.Api;
using Fdash.Api.BlockTest;
using Fdash.Api.Mcp;
using Fdash.Collector;
using Fdash.Core;
using Fdash.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

int failures = 0;
void Check(string name, bool cond) {
    Console.WriteLine((cond ? "PASS  " : "FAIL  ") + name);
    if(!cond) failures++;
}

// --------------------------------------------------------------------------
// 1) Snapshot-Parser: das Format, das mod/fdash-exporter/scripts/publish.lua
//    erzeugt. Bricht das hier, passen Mod und Server nicht mehr zusammen.
// --------------------------------------------------------------------------
const string snapshotJson = """
{"protocol":1,"seq":42,"tick":123456,"jobs":{
  "meta":{"tick":123400,"data":{"version":"2.0.77","save_name":"server","surfaces":["nauvis","vulcanus"],"tick":123400,"seed":987,"mods":["base 2.0.77"]}},
  "power@nauvis":{"tick":123450,"data":{"surface":"nauvis","networks":[{"id":1,"production":1200.0,"consumption":1100.0,"satisfaction":0.9}]}},
  "trains":{"tick":123440,"data":{"problems":[],"totals":{"total":84,"ok":81,"problem":3}}}
}}
""";

ModSnapshot parsed = ModSnapshotParser.Parse(snapshotJson);
Check("snapshot: protocol", parsed.Protocol == 1);
Check("snapshot: seq", parsed.Seq == 42);
Check("snapshot: job count", parsed.Jobs.Count == 3);
Check("snapshot: per-job tick", parsed.Jobs["power@nauvis"].Tick == 123450);
Check("snapshot: payload survives document disposal",
    parsed.Jobs["power@nauvis"].Data.GetProperty("surface").GetString() == "nauvis");
Check("snapshot: global job keeps bare key", parsed.Jobs.ContainsKey("trains"));

// --------------------------------------------------------------------------
// 2) Discovery + Save-Fingerprint aus dem meta-Job.
// --------------------------------------------------------------------------
DiscoveryService discovery = new DiscoveryService(
    Options.Create(new CollectorOptions()), NullLogger<DiscoveryService>.Instance);
Discovery disc = discovery.Parse(parsed.Jobs["meta"].Data);
Check("discovery: surfaces", disc.Surfaces.Length == 2 && disc.Surfaces[0] == "nauvis");
Check("discovery: seed", disc.Seed == 987);
Check("discovery: save id assigned", disc.SaveId.Length == 12);

Discovery d = new Discovery { Seed = 123456789, SaveName = "foo" };
string f1 = SaveFingerprint.Compute(d, null);
string f2 = SaveFingerprint.Compute(d, null);
Check("fingerprint deterministic", f1 == f2 && f1.Length == 12);
Check("fingerprint override wins", SaveFingerprint.Compute(d, "manual") == "manual");

// --------------------------------------------------------------------------
// 3) FileSnapshotSource gegen ein echtes Verzeichnis (so schreibt der Mod).
// --------------------------------------------------------------------------
string tmp = Path.Combine(Path.GetTempPath(), "fdash-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(tmp, "fdash"));
try {
    void WriteMod(string file, long seq, string body) {
        File.WriteAllText(Path.Combine(tmp, "fdash", file), body);
        File.WriteAllText(Path.Combine(tmp, "fdash", "index.json"),
            $"{{\"protocol\":1,\"seq\":{seq},\"tick\":1,\"file\":\"{file}\"}}");
    }

    FileSnapshotSource source = new FileSnapshotSource(tmp, NullLogger.Instance);
    Check("file source: not ready without index", !source.Ready);

    WriteMod("snapshot-0.json", 42, snapshotJson);
    Check("file source: ready", source.Ready);

    ModSnapshot? got = await source.FetchAsync(-1, CancellationToken.None);
    Check("file source: reads snapshot", got != null && got.Seq == 42);

    // Gleiche Sequenz -> nichts Neues, kein erneutes Lesen der grossen Datei.
    ModSnapshot? again = await source.FetchAsync(42, CancellationToken.None);
    Check("file source: seq gating", again == null);

    // Rotation: naechster Snapshot in einer anderen Datei.
    WriteMod("snapshot-1.json", 43, snapshotJson.Replace("\"seq\":42", "\"seq\":43"));
    ModSnapshot? rotated = await source.FetchAsync(42, CancellationToken.None);
    Check("file source: follows rotation", rotated != null && rotated.Seq == 43);

    // Halb geschriebene Datei darf nicht knallen, sondern muss null liefern.
    WriteMod("snapshot-2.json", 44, "{\"protocol\":1,\"seq\":44,\"jobs\":{\"meta\":{\"tick\"");
    ModSnapshot? torn = await source.FetchAsync(43, CancellationToken.None);
    Check("file source: survives torn write", torn == null);

    // Index selbst halb geschrieben.
    File.WriteAllText(Path.Combine(tmp, "fdash", "index.json"), "{\"seq\":");
    ModSnapshot? tornIndex = await source.FetchAsync(43, CancellationToken.None);
    Check("file source: survives torn index", tornIndex == null);
} finally {
    try { Directory.Delete(tmp, true); } catch { /* Aufraeumen ist best effort */ }
}

// --------------------------------------------------------------------------
// 4) RCON-Identifier: Injection wird abgelehnt, nicht escaped.
// --------------------------------------------------------------------------
bool threw = false;
try { RconSnapshotSource.RequireSafeIdentifier("logistics-3'); game.print('x"); } catch { threw = true; }
Check("rcon identifier rejects injection", threw);
Check("rcon identifier accepts valid",
    RconSnapshotSource.RequireSafeIdentifier("logistics-3") == "logistics-3");

// --------------------------------------------------------------------------
// 5) Auto-Research: waehlt die schnellste Tech mit produzierten Packs.
// --------------------------------------------------------------------------
JsonElement researchState = JsonSerializer.SerializeToElement(new {
    queue_len = 0,
    research_speed_bonus = 0.0,
    active_labs = 1,
    lab_speed = 1.0,
    candidates = new object[] {
        // teuer, Packs vorhanden
        new { name = "slow-tech", level = 1, unit_count = 1000.0, energy = 30.0,
              ingredients = new[] { new { name = "automation-science-pack", amount = 1 } } },
        // billig, Packs vorhanden -> soll gewinnen
        new { name = "fast-tech", level = 1, unit_count = 10.0, energy = 30.0,
              ingredients = new[] { new { name = "automation-science-pack", amount = 1 } } },
        // billigste, aber Pack wird nicht produziert -> raus
        new { name = "missing-pack-tech", level = 1, unit_count = 1.0, energy = 1.0,
              ingredients = new[] { new { name = "military-science-pack", amount = 1 } } },
        // billig, aber auf der Blacklist -> raus
        new { name = "blocked-tech", level = 1, unit_count = 2.0, energy = 1.0,
              ingredients = new[] { new { name = "automation-science-pack", amount = 1 } } }
    }
});

AutoResearchService research = new AutoResearchService(
    new NoControl(),
    Options.Create(new CollectorOptions { ResearchBlacklistPrefixes = new[] { "blocked-" } }),
    NullLogger<AutoResearchService>.Instance);

HashSet<string> produced = new() { "automation-science-pack" };
ResearchChoice? choice = research.Evaluate(researchState, produced);
Check("auto-research picks fastest available", choice != null && choice.Tech == "fast-tech");

JsonElement busyQueue = JsonSerializer.SerializeToElement(new { queue_len = 1, candidates = new object[0] });
Check("auto-research skips when queue busy", research.Evaluate(busyQueue, produced) == null);
Check("auto-research is preview without rcon", !research.CanWrite);

// --------------------------------------------------------------------------
// 6) StallDetector: erkennt echten Stall, ignoriert output_full.
// --------------------------------------------------------------------------
StallDetector sd = new StallDetector();
JsonElement prod = JsonSerializer.SerializeToElement(new { items = new[] {
    new { item = "lds", produced_per_min = 0.0 },
    new { item = "gears", produced_per_min = 0.0 } } });
JsonElement asm = JsonSerializer.SerializeToElement(new { by_item = new Dictionary<string, object> {
    ["lds"] = new { status = new Dictionary<string, int> { ["no_ingredients"] = 12 } },
    ["gears"] = new { status = new Dictionary<string, int> { ["output_full"] = 5 } } } });
var stalls = sd.Detect(prod, asm, 0.01, 1000);
Check("stall detects no_ingredients", stalls.Any(s => s.Item == "lds" && s.Reason == "no_ingredients"));
Check("stall ignores output_full", !stalls.Any(s => s.Item == "gears"));

// --------------------------------------------------------------------------
// 7) MetricExtractor gegen die Payloads, die der Mod liefert.
// --------------------------------------------------------------------------
var powerSamples = MetricExtractor.Extract("power", "abc", 5000, parsed.Jobs["power@nauvis"].Data);
Check("metric extractor emits power samples",
    powerSamples.Any(s => s.Metric == "power.production" && Math.Abs(s.Value - 1200.0) < 0.001));
Check("metric extractor labels by surface",
    powerSamples.All(s => s.Labels.Contains("surface=nauvis")));

JsonElement resources = JsonSerializer.SerializeToElement(new {
    surface = "nauvis",
    resources = new Dictionary<string, object> {
        ["iron-ore"] = new { rate_current = 240.0, depletion_seconds = 3600.0 }
    }
});
var resSamples = MetricExtractor.Extract("resources", "abc", 5000, resources);
Check("metric extractor emits depletion",
    resSamples.Any(s => s.Metric == "resource.depletion_seconds" && Math.Abs(s.Value - 3600.0) < 0.001));

// --------------------------------------------------------------------------
// 8) RootCauseAnalyzer: der Port von web/src/lib/shortages.ts. Der Testfall ist
//    bewusst gemein — Kette, Raute UND Kreis in einem Payload:
//
//      circuits <- copper-cable <- copper-plate <- copper-ore   (Kette)
//      engine   <- gears        <- iron-plate                   (Raute ueber
//      circuits <- iron-plate                                    iron-plate)
//      scrap    <- recycled     <- scrap                        (Kreis)
//
//    Wurzeln sind copper-ore und iron-plate: ihnen selbst fehlt nichts.
// --------------------------------------------------------------------------
static object Grp(int total, int starving, Dictionary<string, int> status, Dictionary<string, double>? missing = null)
    => new { total, starving, status, missing, avg_speed = 1.25, recipes = new Dictionary<string, int>() };

JsonElement chain = JsonSerializer.SerializeToElement(new { by_item = new Dictionary<string, object> {
    ["circuits"] = Grp(10, 10, new() { ["no_ingredients"] = 10 },
        new() { ["copper-cable"] = 50, ["iron-plate"] = 20 }),
    ["copper-cable"] = Grp(4, 4, new() { ["no_ingredients"] = 4 }, new() { ["copper-plate"] = 30 }),
    ["copper-plate"] = Grp(6, 6, new() { ["no_ingredients"] = 6 }, new() { ["copper-ore"] = 100 }),
    ["copper-ore"] = Grp(3, 0, new() { ["working"] = 3 }),
    ["engine"] = Grp(5, 5, new() { ["no_ingredients"] = 5 }, new() { ["gears"] = 10 }),
    ["gears"] = Grp(8, 8, new() { ["item_ingredient_shortage"] = 8 }, new() { ["iron-plate"] = 40 }),
    ["iron-plate"] = Grp(20, 0, new() { ["working"] = 20 }),
    ["scrap"] = Grp(2, 2, new() { ["no_ingredients"] = 2 }, new() { ["recycled"] = 5 }),
    ["recycled"] = Grp(2, 2, new() { ["no_ingredients"] = 2 }, new() { ["scrap"] = 5 })
} });

List<RootCause> causes = RootCauseAnalyzer.ComputeRootCauses(chain);
RootCause? copperOre = causes.FirstOrDefault(c => c.Item == "copper-ore");
RootCause? ironPlate = causes.FirstOrDefault(c => c.Item == "iron-plate");
Check("rootcause: chain resolves to the ore", copperOre != null);
Check("rootcause: copper-ore blocks the whole chain",
    copperOre != null && copperOre.BlockedItems.Count == 3);   // circuits, copper-cable, copper-plate
Check("rootcause: diamond counted once per consumer",
    ironPlate != null && ironPlate.BlockedItems.Count == 3);   // circuits, engine, gears
// Jede Abnehmer-Gruppe zaehlt ihre eigene Fehlmenge bei: circuits 20 direkt,
// gears 40 direkt, engine noch einmal 40 ueber gears. Ein geteilter Engpass
// wiegt damit so schwer, wie viele Gruppen an ihm haengen — genau so ist es im
// Frontend auch gemeint.
Check("rootcause: amount is summed per consumer group",
    ironPlate != null && Math.Abs(ironPlate.Amount - 100) < 0.001);
Check("rootcause: intermediate is not a root", !causes.Any(c => c.Item == "copper-cable"));
Check("rootcause: cycle does not hang or produce a root",
    !causes.Any(c => c.Item == "scrap" || c.Item == "recycled"));
Check("rootcause: sorted by affected machines",
    causes.Count >= 2 && causes[0].Machines >= causes[1].Machines);
Check("rootcause: knows whether the root is produced here",
    ironPlate != null && ironPlate.Produced && ironPlate.OwnStatus.GetValueOrDefault("working") == 20);

List<ShortageNode> tree = RootCauseAnalyzer.BuildShortageTree("circuits",
    RootCauseAnalyzer.BuildMissingMap(chain));
Check("shortage tree: sorted by amount, largest first",
    tree.Count == 2 && tree[0].Item == "copper-cable");
Check("shortage tree: marks the leaf as root", tree.Any(n => n.Item == "iron-plate" && n.IsRoot));
Check("shortage tree: descends the chain",
    tree[0].Children.Count == 1 && tree[0].Children[0].Item == "copper-plate");

// --------------------------------------------------------------------------
// 9) TrainWatcher: Dauer laeuft mit, Zustandswechsel setzt zurueck, geloeste
//    Probleme werden vergessen.
// --------------------------------------------------------------------------
static JsonElement Trains(string state) => JsonSerializer.SerializeToElement(new {
    problems = new[] { new { id = 7, surface = "nauvis", state, schedule_station = "Eisen Abladen",
        cargo = new[] { new { name = "iron-ore", count = 4000 } } } },
    totals = new { total = 40, ok = 39, problem = 1 }
});

TrainWatcher watcher = new TrainWatcher();
watcher.Detect(Trains("no_path"), 1000);
TrainReport later = watcher.Detect(Trains("no_path"), 1180);
Check("train watcher: counts how long the train has been stuck",
    later.Problems.Count == 1 && later.Problems[0].StuckSeconds == 180);
Check("train watcher: keeps cargo and destination",
    later.Problems[0].ScheduleStation == "Eisen Abladen" && later.Problems[0].Cargo.Count == 1);
TrainReport changed = watcher.Detect(Trains("destination_full"), 1200);
Check("train watcher: a new state restarts the clock", changed.Problems[0].StuckSeconds == 0);
JsonElement noProblems = JsonSerializer.SerializeToElement(new {
    problems = Array.Empty<object>(), totals = new { total = 40, ok = 40, problem = 0 } });
Check("train watcher: forgets trains that run again",
    watcher.Detect(noProblems, 1300).Problems.Count == 0);

// --------------------------------------------------------------------------
// 10) TrendCalculator: Richtung aus zwei Fensterhaelften.
// --------------------------------------------------------------------------
static IReadOnlyList<Sample> Series(params double[] values) {
    List<Sample> list = new List<Sample>();
    for(int i = 0; i < values.Length; i++) list.Add(new Sample("s", "m", "l", 1000 + i * 10, values[i]));
    return list;
}
Check("trend: rising", TrendCalculator.FromSamples(Series(10, 10, 20, 20), 1000, 1040, 0.05).Direction == "rising");
Check("trend: falling", TrendCalculator.FromSamples(Series(20, 20, 10, 10), 1000, 1040, 0.05).Direction == "falling");
Check("trend: stable", TrendCalculator.FromSamples(Series(10, 10, 10, 10), 1000, 1040, 0.05).Direction == "stable");
Check("trend: too little data stays unknown",
    TrendCalculator.FromSamples(Series(10), 1000, 1040, 0.05).Direction == "unknown");
Check("trend: raw resolution for short windows", TrendCalculator.ResolutionFor(600) == Resolution.Raw);
Check("trend: hourly resolution for very long windows",
    TrendCalculator.ResolutionFor(120 * 86400) == Resolution.Hour);

// --------------------------------------------------------------------------
// 11) ProblemAnalyzer + MCP-Tools gegen einen Bus, wie ihn der Collector fuellt.
// --------------------------------------------------------------------------
SnapshotBus bus = new SnapshotBus();
long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
async Task Publish(string job, object payload) =>
    await bus.PublishAsync(new Snapshot(job, "testsave", now, FdashJson.ToElement(payload)));

await Publish("meta", new { surfaces = new[] { "nauvis" }, tick = 3600 * 60 * 100, seed = 1 });
await bus.PublishAsync(new Snapshot("assemblers@nauvis", "testsave", now, chain));
await Publish("power@nauvis", new { surface = "nauvis", networks = new[] { new {
    id = 1, production = 40e6, consumption = 80e6, satisfaction = 0.5, capacity = 50e6,
    accumulators = new { count = 10, energy = 1e6, capacity = 100e6, charge_rate = 0.0, discharge_rate = 5e6 } } } });
await Publish("trains_derived", new { total = 40, ok = 39, problem = 1, problems = new[] {
    new { id = 7, state = "no_path", schedule_station = "Eisen", stuck_seconds = 900 } } });

SnapshotView view = new SnapshotView(bus);
ProblemAnalyzer analyzer = new ProblemAnalyzer(view, Options.Create(new CollectorOptions()));
List<Problem> found = analyzer.Analyze();
Check("problems: power shortfall detected", found.Any(p => p.Domain == "power" && p.Severity > 0.4));
Check("problems: draining accumulators detected",
    found.Any(p => p.Domain == "power" && p.Title.Contains("Akkus")));
Check("problems: shortage roots detected", found.Any(p => p.Domain == "shortage"));
Check("problems: stuck train detected", found.Any(p => p.Domain == "trains" && p.Severity > 0.8));
Check("problems: sorted by severity, worst first",
    found.Count >= 2 && found[0].Severity >= found[^1].Severity);
Check("problems: every entry explains itself",
    found.All(p => p.Title.Length > 0 && p.Detail.Length > 0));

// Ein Payload in Pyanodons-Groesse: 600 Gruppen, jede mit fehlenden Zutaten.
Dictionary<string, object> huge = new Dictionary<string, object>();
for(int i = 0; i < 600; i++) {
    huge["item-with-a-fairly-long-modded-name-" + i] = Grp(40, 40,
        new() { ["no_ingredients"] = 40 },
        new() { ["ingredient-" + i] = 12.5, ["another-ingredient-" + i] = 7.5 });
}
await bus.PublishAsync(new Snapshot("assemblers@nauvis", "testsave", now,
    JsonSerializer.SerializeToElement(new { by_item = huge, no_recipe = 12 })));

McpOptions mcpOptions = new McpOptions();
string machineAnswer = MachineTools.GetMachineStatusSummary(view, Options.Create(mcpOptions));
Check("token budget: machine summary stays within MaxResponseChars",
    machineAnswer.Length <= mcpOptions.MaxResponseChars);
Check("token budget: truncation is reported, not silent",
    machineAnswer.Contains("\"truncated\":true") && machineAnswer.Contains("\"total_available\":600"));

await new ProblemsDerivedJob(bus, new ProblemAnalyzer(view, Options.Create(new CollectorOptions())))
    .RunAsync(new ModSnapshot(1, 1, 1, new Dictionary<string, ModJob>()), "testsave", now, default);
// Laeuft die Ursachensuche, ersetzt sie Fehlmengen und "Ziel voll".
await Publish("bottlenecks@nauvis", new { roots = new[] { new { item = "sb-oxide", reason = "zu wenig", action = "mehr",
    trains = 2, chests = 0, research = false, minor = false, score = 6, blocked = new[] { new { item = "plasmids" } } } } });
List<Problem> withRoots = new ProblemAnalyzer(view, Options.Create(new CollectorOptions())).Analyze();
Check("problems: root causes replace raw shortages",
    withRoots.Any(p => p.Domain == "bottleneck" && p.Title.StartsWith("sb-oxide")) && !withRoots.Any(p => p.Domain == "shortage"));

string problemAnswer = FactoryTools.GetProblems(view, Options.Create(mcpOptions));
Check("token budget: problem list stays within MaxResponseChars",
    problemAnswer.Length <= mcpOptions.MaxResponseChars);
Check("token budget: every answer carries its age",
    problemAnswer.Contains("data_age_seconds") && machineAnswer.Contains("data_age_seconds"));

// --------------------------------------------------------------------------
// 12) Prototyp-Export und Rezeptbaum. Der Export wird aus einer echten Datei
//     gelesen, weil genau dort die Fallen liegen: unendliche Technologien
//     melden max_level = 4294967295, was in kein int passt und frueher den
//     ganzen Collector in seinen Backoff getrieben hat.
// --------------------------------------------------------------------------
string protoDir = Path.Combine(Path.GetTempPath(), "fdash-proto-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(protoDir, "fdash"));
try {
    File.WriteAllText(Path.Combine(protoDir, "fdash", "prototypes.json"), """
    {
      "recipes": {
        "circuit":      { "category": "crafting", "e": 0.5, "prodmod": true,
                          "ing": [{"n":"copper-cable","t":"item","a":3},{"n":"iron-plate","t":"item","a":1}],
                          "prod": [{"n":"circuit","t":"item","a":1}] },
        "copper-cable": { "e": 0.5, "ing": [{"n":"copper-plate","t":"item","a":1}],
                          "prod": [{"n":"copper-cable","t":"item","a":2}] },
        "copper-plate": { "e": 3.2, "ing": [{"n":"copper-ore","t":"item","a":1}],
                          "prod": [{"n":"copper-plate","t":"item","a":1}] },
        "scrap-back":   { "e": 1, "ing": [{"n":"circuit","t":"item","a":1}],
                          "prod": [{"n":"copper-cable","t":"item","a":1,"p":0.25}] }
      },
      "resources": { "copper-ore": { "infinite": false, "mining_time": 1, "product": "copper-ore" } },
      "technologies": {
        "electronics":     { "count": 100, "e": 15, "unlocks": ["circuit","copper-cable"],
                             "pre": ["automation"], "max_level": 1 },
        "mining-prod":     { "count": 500, "e": 60, "max_level": 4294967295, "upgrade": true }
      },
      "fluid_names": { "water": true },
      "entities": {}, "icon_stems": {}
    }
    """);

    PrototypeExporter protoExporter = new PrototypeExporter(
        Options.Create(new CollectorOptions { ScriptOutputPath = protoDir }),
        NullLogger<PrototypeExporter>.Instance);
    Check("prototypes: file loads", await protoExporter.TryLoadAsync(default));
    Check("prototypes: recipes parsed", protoExporter.Recipes.Count == 4);
    Check("prototypes: productivity flag survives",
        protoExporter.Recipes["circuit"].AllowProductivity && !protoExporter.Recipes["copper-cable"].AllowProductivity);
    Check("prototypes: technologies parsed", protoExporter.Technologies.Count == 2);
    Check("prototypes: infinite tech does not overflow max_level",
        protoExporter.Technologies["mining-prod"].MaxLevel == null && protoExporter.Technologies["electronics"].MaxLevel == 1);
    Check("prototypes: unlock index is inverted",
        protoExporter.UnlockedBy["circuit"].Contains("electronics"));

    RecipeQuery recipes = new RecipeQuery(protoExporter);
    Check("recipes: producer lookup", recipes.ProducedBy("circuit").Contains("circuit"));
    Check("recipes: consumer lookup", recipes.ConsumedBy("copper-cable").Contains("circuit"));

    JsonElement prodPayload = JsonSerializer.SerializeToElement(new { items = new[] {
        new { item = "circuit", produced_per_min = 30.0, consumed_per_min = 10.0 },
        new { item = "copper-cable", produced_per_min = 90.0, consumed_per_min = 90.0 } } });
    JsonElement asmPayload = JsonSerializer.SerializeToElement(new { by_item = new Dictionary<string, object> {
        ["circuit"] = new { total = 4, avg_speed = 1.25, recipes = new Dictionary<string, int> { ["circuit"] = 4 } } } });

    RecipeNode chainTree = recipes.Build("circuit", 3, false, true,
        RecipeQuery.StateFrom(prodPayload, asmPayload), RecipeQuery.MachinesFrom(asmPayload));
    Check("recipes: live rate is attached", Math.Abs(chainTree.State.ProducedPerMin - 30) < 0.001 && chainTree.State.Machines == 4);
    Check("recipes: the built recipe comes first", chainTree.Recipes[0].MachinesRunningIt == 4);
    Check("recipes: chain descends to the ore",
        chainTree.Children.Any(c => c.Item == "copper-cable" && c.Children.Any(g => g.Item == "copper-plate")));
    Check("recipes: recycling cycle terminates", chainTree.Children.Count > 0);

    RecipeNode shallow = recipes.Build("circuit", 1, false, true,
        RecipeQuery.StateFrom(prodPayload, asmPayload), RecipeQuery.MachinesFrom(asmPayload));
    Check("recipes: depth limit is distinguishable from a real leaf",
        shallow.Children.All(c => c.DepthLimited || c.IsLeaf)
        && shallow.Children.Any(c => c.Item == "copper-cable" && c.DepthLimited && !c.IsLeaf));
    Check("recipes: ore is a real leaf, not a depth limit",
        recipes.Build("copper-plate", 3, false, true,
            RecipeQuery.StateFrom(prodPayload, asmPayload), RecipeQuery.MachinesFrom(asmPayload))
        .Children.Any(c => c.Item == "copper-ore" && c.IsLeaf && !c.DepthLimited));

    // Eine Stufe statt eines Baums: das Werkzeug fuer "erst schauen, dann
    // gezielt tiefer". Es darf genau nicht rekursiv werden.
    SnapshotBus recipeBus = new SnapshotBus();
    await recipeBus.PublishAsync(new Snapshot("meta", "testsave", now,
        FdashJson.ToElement(new { surfaces = new[] { "nauvis" } })));
    await recipeBus.PublishAsync(new Snapshot("assemblers@nauvis", "testsave", now, asmPayload));
    SnapshotView recipeView = new SnapshotView(recipeBus);

    string oneLevel = RecipeTools.GetRecipeIngredients(recipeView, protoExporter,
        Options.Create(mcpOptions), "circuit,copper-ore,not-a-thing");
    Check("ingredients: direct ingredients are listed",
        oneLevel.Contains("copper-cable") && oneLevel.Contains("iron-plate"));
    // copper-plate haengt eine Ebene unter copper-cable — taucht es auf, ist
    // die Rekursion zurueck, die dieses Werkzeug gerade vermeiden soll.
    Check("ingredients: stops after one level",
        !oneLevel.Contains("copper-plate"));
    Check("ingredients: output count comes along",
        RecipeTools.GetRecipeIngredients(recipeView, protoExporter,
            Options.Create(mcpOptions), "copper-cable").Contains("\"produces\":2"));
    Check("ingredients: ore is raw, a typo is unknown",
        oneLevel.Contains("\"raw_items\":[\"copper-ore\"]")
        && oneLevel.Contains("\"unknown_items\":[\"not-a-thing\"]"));
    Check("ingredients: the built recipe is the one reported",
        oneLevel.Contains("\"machines_running_it\":4") && !oneLevel.Contains("arbitrary_pick"));
    // copper-cable entsteht auch aus dem Recyclingrezept scrap-back, und keines
    // von beiden steht in dieser Testfabrik.
    Check("ingredients: an unbuilt pick among several says so",
        RecipeTools.GetRecipeIngredients(recipeView, protoExporter, Options.Create(mcpOptions), "copper-cable")
            .Contains("\"arbitrary_pick\":true"));

    string wholeTree = RecipeTools.GetRecipeTree(recipeView, protoExporter, Options.Create(mcpOptions), "circuit");
    Check("ingredients: cheaper than the tree it replaces", oneLevel.Length < wholeTree.Length);

    // ----------------------------------------------------------------------
    // 12b) BottleneckAnalyzer: vom wartenden Zug zur Ursache. Die Fabrik ist
    //      circuit <- copper-cable <- copper-plate, dazu Eisen im Ueberfluss.
    // ----------------------------------------------------------------------
    const string inTag = "[virtual-signal=signal-input]", outTag = "[virtual-signal=signal-output]";
    static object SiteOf(string r, int x, double done, string status, object? miss = null, object? near = null,
        object? full = null, int run = 4, string[]? output = null) => new {
            r, n = 4, x, y = 0, done, run, speed = 4.0, st = new Dictionary<string, int> { [status] = 4 },
            miss, near, full, @out = output
        };
    async Task<BottleneckReport> FindRoots(object[] before, object[] after, object[] waiting,
            object? requests = null, object? labs = null, object? stations = null) {
        SnapshotBus b = new SnapshotBus();
        BottleneckAnalyzer a = new BottleneckAnalyzer(new SnapshotView(b), protoExporter);
        BottleneckReport report = new BottleneckReport();
        long tick = 1_000_000;
        // Zwei Durchlaeufe im Abstand von fuenf Spielminuten, sonst gibt es keine gemessene Auslastung.
        foreach(object[] sites in new[] { before, after }) {
            async Task Put(string job, object payload) =>
                await b.PublishAsync(new Snapshot(job, "s", now, FdashJson.ToElement(payload)));
            await Put("meta", new { surfaces = new[] { "nauvis" }, tick });
            await Put("sites@nauvis", new { tick, sites, labs });
            await Put("trains", new { waiting });
            await Put("research_state@nauvis", new { queue_len = 1 });
            await Put("stations@nauvis", new { stations = stations ?? new Dictionary<string, object> {
                ["[item=circuit]" + inTag] = new { at = new[] { new[] { 0, 0, 0, 0 } } } } });
            if(requests != null) await Put("requests@nauvis", new { items = requests });
            report = a.Analyze("nauvis");
            tick += 5 * 3600;
        }
        return report;
    }
    object circuitTrain = new { id = 1, station = "[item=circuit]" + inTag, surface = "nauvis", ticks = 90000 };
    Dictionary<string, int> Of(string name) => new Dictionary<string, int> { [name] = 4 };
    // 4 Maschinen, 5 Minuten: bei circuit und copper-cable (0,5 s) sind 2400 Zyklen das Maximum, bei copper-plate 375.
    object[] start = { SiteOf("circuit", 10, 100, "working"), SiteOf("copper-cable", 20, 100, "working"), SiteOf("copper-plate", 30, 100, "working") };

    BottleneckReport chained = await FindRoots(start, new[] {
        SiteOf("circuit", 10, 600, "item_ingredient_shortage", Of("copper-cable")),
        SiteOf("copper-cable", 20, 700, "item_ingredient_shortage", Of("copper-plate")),
        SiteOf("copper-plate", 30, 470, "working") }, new[] { circuitTrain });
    Check("bottleneck: only the root is reported", chained.Roots.Count == 1 && chained.Roots[0].Item == "copper-plate");
    Check("bottleneck: saturated producers are too few", chained.Roots[0].Kind == "too_few" && !chained.Roots[0].Minor);
    Check("bottleneck: the way down is kept",
        string.Join(">", chained.Roots[0].Blocked[0].Chain.Select(c => c.Item)) == "circuit>copper-cable>copper-plate");

    BottleneckReport quiet = await FindRoots(start, new[] { SiteOf("circuit", 10, 100, "full_output") }, Array.Empty<object>());
    Check("bottleneck: idle machines nobody waits for are silent", quiet.Roots.Count == 0);
    BottleneckReport brief = await FindRoots(start, start, new object[] {
        new { id = 1, station = "[item=circuit]" + inTag, surface = "nauvis", ticks = 600 },
        new { id = 2, station = "[item=circuit]" + outTag, surface = "nauvis", ticks = 90000 } });
    Check("bottleneck: short waits and unloading stations do not count", brief.WaitingTrains == 0 && brief.Roots.Count == 0);

    BottleneckReport slowArm = await FindRoots(start, new[] {
        SiteOf("circuit", 10, 600, "item_ingredient_shortage", Of("copper-cable"), Of("copper-cable")),
        SiteOf("copper-cable", 20, 100, "full_output") }, new[] { circuitTrain });
    Check("bottleneck: goods right next to the machine blame the inserter",
        slowArm.Roots.Single().Kind == "inserter" && slowArm.Roots[0].Item == "circuit");

    BottleneckReport delivery = await FindRoots(start, new[] {
        SiteOf("circuit", 10, 600, "item_ingredient_shortage", Of("copper-cable")),
        SiteOf("copper-cable", 20, 100, "full_output") }, new[] { circuitTrain });
    Check("bottleneck: plenty made but missing is a transport problem",
        delivery.Roots.Single().Kind == "transport" && delivery.Roots[0].Item == "copper-cable");

    // Dieselbe Zutat steht weit weg reichlich, der eigene Block hungert trotzdem.
    BottleneckReport local = await FindRoots(start.Append(SiteOf("copper-cable", 5000, 100, "full_output")).ToArray(), new[] {
        SiteOf("circuit", 10, 600, "item_ingredient_shortage", Of("copper-cable")),
        SiteOf("copper-cable", 20, 2480, "working"), SiteOf("copper-cable", 5000, 100, "full_output") }, new[] { circuitTrain });
    Check("bottleneck: a full site far away does not hide the local shortage",
        local.Roots.Single().Item == "copper-cable" && local.Roots[0].Kind == "too_few");

    object oreTrain = new { id = 3, station = "[item=copper-ore]" + inTag, surface = "nauvis", ticks = 90000 };
    object[] drills = { SiteOf("mine:copper-ore", 10, 0, "waiting_for_space_in_destination", output: new[] { "stone", "copper-ore" }) };
    BottleneckReport overflow = await FindRoots(drills, drills, new[] { oreTrain });
    Check("bottleneck: a full by-product is the root", overflow.Roots.Single().Item == "stone" && overflow.Roots[0].Kind == "blocked");

    // Ein Block im Bau ist kein Fehler; gesucht wird hinter ihm weiter.
    object labsMissing = new { total = 10, working = 0, miss = new Dictionary<string, int> { ["circuit"] = 10 } };
    BottleneckReport site = await FindRoots(start, new[] {
        SiteOf("circuit", 10, 0, "item_ingredient_shortage", Of("copper-cable"), run: 0),
        SiteOf("copper-cable", 20, 2480, "working") }, Array.Empty<object>(), labs: labsMissing);
    Check("bottleneck: research demand passes an unfinished block",
        site.Roots.Single().Item == "copper-cable" && site.Roots[0].Research);
    BottleneckReport unused = await FindRoots(start, new[] { SiteOf("circuit", 10, 0, "no_ingredients", run: 0) },
        Array.Empty<object>(), labs: labsMissing);
    Check("bottleneck: an unfinished block alone stays out of the main list",
        unused.Roots.Single().Kind == "not_started" && unused.Roots[0].Minor);

    BottleneckReport chests = await FindRoots(start, start, Array.Empty<object>(), new Dictionary<string, object> {
        ["copper-cable"] = new { boxes = 5, unavailable = 4, empty = 4, missing = 80, pos = new[] { new[] { 1, 2 } } },
        ["copper-plate"] = new { boxes = 5, unavailable = 0, empty = 0, missing = 80 },
        ["mystery"] = new { boxes = 1, unavailable = 1, empty = 1, missing = 5 } });
    Check("bottleneck: only chests the network cannot serve are listed",
        chests.Undelivered.Count == 2 && chests.Undelivered[0].Item == "copper-cable" && chests.Undelivered[0].Positions.Count == 1);
    Check("bottleneck: an item nobody makes says so",
        chests.Undelivered[1].RootKind == "not_produced" && chests.Roots.Single(r => r.Item == "mystery").Minor);

    // Der Zug steht, die Zutat kommt per Zug, und an ihrer Beladestation ist eine volle Ladung frei.
    Dictionary<string, object> trainStops = new Dictionary<string, object> {
        ["[item=circuit]" + inTag] = new { at = new[] { new[] { 0, 0, 0, 0 } } },
        ["[item=copper-cable]" + outTag] = new { at = new[] { new[] { 15, 0, 1, 0 } } },
        ["[item=copper-cable]" + inTag] = new { at = new[] { new[] { 4000, 0, 1, 0 } } } };
    BottleneckReport underway = await FindRoots(start, new[] {
        SiteOf("circuit", 10, 600, "item_ingredient_shortage", Of("copper-cable")),
        SiteOf("copper-cable", 4000, 700, "working") }, new[] { circuitTrain }, stations: trainStops);
    Check("bottleneck: a ready loading station means transport, not production", underway.Roots.Single().Kind == "transport");

    // ----------------------------------------------------------------------
    // 13) ChainDiagnoser: die erste klemmende Stufe, nicht irgendeine. Der Fall
    //     ist der haeufigste echte: das Endprodukt hungert, die Stufe darunter
    //     staut am Ausgang — die Ursache liegt also NICHT bei der Zutat, die
    //     fehlt, sondern beim Nebenprodukt, das niemand abnimmt.
    // ----------------------------------------------------------------------
    JsonElement chainProd = JsonSerializer.SerializeToElement(new { items = new[] {
        new { item = "circuit", produced_per_min = 10.0, consumed_per_min = 60.0 },
        new { item = "copper-cable", produced_per_min = 5.0, consumed_per_min = 30.0 },
        new { item = "copper-plate", produced_per_min = 200.0, consumed_per_min = 5.0 } } });
    JsonElement chainAsm = JsonSerializer.SerializeToElement(new { by_item = new Dictionary<string, object> {
        ["circuit"] = new { total = 4, avg_speed = 1.0,
            status = new Dictionary<string, int> { ["no_ingredients"] = 4 },
            recipes = new Dictionary<string, int> { ["circuit"] = 4 } },
        ["copper-cable"] = new { total = 2, avg_speed = 1.0,
            status = new Dictionary<string, int> { ["full_output"] = 2 },
            recipes = new Dictionary<string, int> { ["copper-cable"] = 2 } },
        ["copper-plate"] = new { total = 8, avg_speed = 1.0,
            status = new Dictionary<string, int> { ["working"] = 8 },
            recipes = new Dictionary<string, int> { ["copper-plate"] = 8 } } } });

    ChainDiagnosis diag = new ChainDiagnoser(protoExporter)
        .Diagnose("circuit", 60, 5, chainProd, chainAsm);
    Check("chain: finds the blocked stage, not the hungry one",
        diag.RootCause != null && diag.RootCause.Item == "copper-cable"
        && diag.RootCause.Reason == "full_output");
    Check("chain: explains itself in words",
        diag.Detail.Contains("copper-cable") && diag.SuggestedAction.Length > 0);
    Check("chain: required rate propagates through the recipe",
        diag.Chain.Any(s => s.Item == "copper-cable" && Math.Abs(s.RequiredPerMin - 180) < 0.1));
    Check("chain: a healthy stage is not reported",
        diag.Chain.All(s => s.Item != "copper-plate" || s.Ok));

    ChainDiagnosis fine = new ChainDiagnoser(protoExporter)
        .Diagnose("copper-plate", 10, 3, chainProd, chainAsm);
    Check("chain: nothing wrong stays nothing wrong", fine.RootCause == null);

    // ----------------------------------------------------------------------
    // 14) ProductionPlanner: Maschinenzahl und der limitierende Schritt.
    //     circuit braucht 0.5 s je Craft -> 120 Crafts/min je Maschine.
    //     60/min Ziel = 0.5 Maschinen; copper-cable: 3 je circuit = 180/min,
    //     Rezept liefert 2 Stueck in 0.5 s -> 240/min je Maschine = 0.75.
    // ----------------------------------------------------------------------
    ProductionPlan plan = new ProductionPlanner(protoExporter)
        .Plan("circuit", 60, 3, chainProd, chainAsm);
    PlanStep? circuitStep = plan.Steps.FirstOrDefault(s => s.Item == "circuit");
    PlanStep? cableStep = plan.Steps.FirstOrDefault(s => s.Item == "copper-cable");
    Check("plan: machine count uses recipe time and measured speed",
        circuitStep != null && Math.Abs(circuitStep.MachinesNeeded - 0.5) < 0.05);
    Check("plan: ingredient rate accounts for output count",
        cableStep != null && Math.Abs(cableStep.RequiredPerMin - 180) < 0.1
        && Math.Abs(cableStep.MachinesNeeded - 0.75) < 0.05);
    Check("plan: limiting step is the worst covered one",
        plan.LimitingStep != null && plan.LimitingStep.Item == "copper-cable");
    Check("plan: productivity flag is carried through",
        circuitStep != null && circuitStep.AllowProductivity);
} finally {
    try { Directory.Delete(protoDir, true); } catch { }
}

// --------------------------------------------------------------------------
// 15) TechGraph: "was fehlt mir bis Technologie X". Der Laufzeit-Job meldet nur
//     die Kandidaten und — gedeckelt — die, denen genau eine Voraussetzung
//     fehlt. Der Erforscht-Stand muss also entweder gemeldet oder aus den
//     Kandidaten hergeleitet werden, und beides muss dasselbe ergeben.
//
//     Baum: base <- mid <- gate <- deep <- goal, goal haengt zusaetzlich an mid.
//     Kandidat ist nur gate, also sind base und mid erforscht.
// --------------------------------------------------------------------------
TechProto Tech(string name, params string[] pre) => new TechProto {
    Name = name, UnitCount = 100, UnitEnergy = 30,
    Prerequisites = pre.ToList(),
    Packs = new List<RecipeIo> { new RecipeIo { Name = "automation-science-pack", Amount = 1 } },
    UnlockedRecipes = new List<string> { name + "-recipe" }
};

Dictionary<string, TechProto> techTree = new Dictionary<string, TechProto> {
    ["base"] = Tech("base"),
    ["mid"] = Tech("mid", "base"),
    ["gate"] = Tech("gate", "mid"),
    ["deep"] = Tech("deep", "gate"),
    ["goal"] = Tech("goal", "deep", "mid")
};
JsonElement techState = FdashJson.ToElement(new {
    candidates = new[] { new { name = "gate" } },
    active_labs = 0, total_labs = 10, lab_speed = 1.0, research_speed_bonus = 0.0
});

TechGraph derivedGraph = new TechGraph(techTree, techState);
Check("tech: derives researched from the candidate list",
    derivedGraph.Source == "derived" && derivedGraph.IsResearched("base") && derivedGraph.IsResearched("mid"));
Check("tech: a candidate is not researched",
    !derivedGraph.IsResearched("gate") && derivedGraph.StatusOf("gate") == TechStatus.Available);
Check("tech: anything behind a candidate is blocked",
    derivedGraph.StatusOf("deep") == TechStatus.Blocked && derivedGraph.StatusOf("goal") == TechStatus.Blocked);
Check("tech: unknown name is distinguishable from blocked",
    derivedGraph.StatusOf("does-not-exist") == TechStatus.Unknown && !derivedGraph.Knows("does-not-exist"));
Check("tech: only the missing direct prerequisites are reported",
    derivedGraph.MissingPrerequisites("goal").SequenceEqual(new[] { "deep" }));

List<string> goalPath = derivedGraph.ResearchPath("goal");
Check("tech: path holds every unresearched step, target last",
    goalPath.SequenceEqual(new[] { "gate", "deep", "goal" }));
Check("tech: path is empty for something already researched",
    derivedGraph.ResearchPath("mid").Count == 0);

// Die gemeldete Liste hat Vorrang — sie kennt auch abgeschaltete Technologien,
// die die Herleitung faelschlich fuer erforscht haelt.
TechGraph reportedGraph = new TechGraph(techTree, techState,
    new HashSet<string>(StringComparer.Ordinal) { "base", "mid", "gate" });
Check("tech: reported list wins over the derivation",
    reportedGraph.Source == "reported" && reportedGraph.IsResearched("gate")
    && reportedGraph.ResearchPath("goal").SequenceEqual(new[] { "deep", "goal" }));

// Ein Zyklus entsteht durch ein Mod-Update schneller als man denkt; er darf
// nicht in einen Stack Overflow laufen. Ohne Kandidaten: waere x einer, waere y
// als seine Voraussetzung nachweislich erforscht und der Zyklus aufgeloest.
Dictionary<string, TechProto> cyclic = new Dictionary<string, TechProto> {
    ["x"] = Tech("x", "y"),
    ["y"] = Tech("y", "x")
};
TechGraph cyclicGraph = new TechGraph(cyclic, FdashJson.ToElement(new { candidates = Array.Empty<object>() }));
Check("tech: a prerequisite cycle terminates", cyclicGraph.ResearchPath("y").Count > 0);

TechLedger ledger = new TechLedger();
Check("tech ledger: nothing remembered yet", ledger.Researched("save-a") == null);
ledger.Observe(FdashJson.ToElement(new { researched = new[] { "base", "mid" } }), "save-a");
Check("tech ledger: keeps the reported list", ledger.Researched("save-a")?.Contains("mid") == true);
ledger.Observe(FdashJson.ToElement(new { candidates = new[] { new { name = "gate" } } }), "save-a");
Check("tech ledger: a payload without the list changes nothing",
    ledger.Researched("save-a")?.Count == 2);
Check("tech ledger: another save does not inherit it", ledger.Researched("save-b") == null);

// --------------------------------------------------------------------------
// 16) Stationsnamen als Warenliste. Factorio kennt kein "diese Station liefert
//     Eisen" — die Information steht nur im Namen, und die Namen kommen aus
//     einem Blueprint-Schema: [item=x][virtual-signal=signal-input] liefert.
//     Die Faelle, an denen eine naive Lesart scheitert, stehen alle im echten
//     Save: Beitext hinter dem Tag, ein virtuelles Signal als Ware und
//     Stationen ganz ohne Rolle.
// --------------------------------------------------------------------------
Check("station name: input signal marks a provider",
    StationNames.Parse("[item=iron-plate][virtual-signal=signal-input]") is { Item: "iron-plate", Type: "item", Provides: true, Requests: false });
Check("station name: output signal marks a consumer",
    StationNames.Parse("[item=iron-ore][virtual-signal=signal-output]") is { Item: "iron-ore", Requests: true, Provides: false });
Check("station name: text after the tag does not hide the fluid",
    StationNames.Parse("[fluid=steam]150°C[virtual-signal=signal-input]") is { Item: "steam", Type: "fluid", Provides: true });
Check("station name: a virtual signal can be the ware itself",
    StationNames.Parse("[virtual-signal=signal-fire][virtual-signal=signal-input]") is { Item: "signal-fire", Type: "virtual-signal", Provides: true });
Check("station name: quality rides on the item tag",
    StationNames.Parse("[item=iron-plate,quality=rare][virtual-signal=signal-input]").Item == "iron-plate");
Check("station name: a depot has no role",
    !StationNames.Parse("New[item=cargo-wagon]").HasRole);
Check("station name: a plain name yields nothing",
    StationNames.Parse("Refuel West") is { Item: null, Provides: false, Requests: false });

object Stop(int stops) => new { stops, trains = 0 };
await bus.PublishAsync(new Snapshot("stations@nauvis", "testsave", now, FdashJson.ToElement(new {
    surface = "nauvis",
    stations = new Dictionary<string, object> {
        ["[item=iron-plate][virtual-signal=signal-input]"] = Stop(6),
        ["[item=iron-plate][virtual-signal=signal-output]"] = Stop(3),
        ["[fluid=steam][virtual-signal=signal-input]"] = Stop(2),
        ["[item=ash][virtual-signal=signal-input]"] = Stop(1),
        ["[item=ash]O[virtual-signal=signal-input]"] = Stop(2),
        ["[item=iron-ore][virtual-signal=signal-output]"] = Stop(4),
        ["New[item=cargo-wagon]"] = Stop(12)
    } })));

string netProvide = TrainTools.GetTrainNetworkItems(view, Options.Create(mcpOptions));
Check("network items: only what a station actually provides",
    netProvide.Contains("iron-plate") && netProvide.Contains("steam") && !netProvide.Contains("iron-ore"));
Check("network items: stations without a role are counted, not listed",
    !netProvide.Contains("cargo-wagon") && netProvide.Contains("\"stations_total\":7"));
Check("network items: fluids are marked as such", netProvide.Contains("\"type\":\"fluid\""));
Check("network items: two names for one ware collapse into one entry",
    netProvide.Contains("\"name\":\"ash\",\"stops\":3,\"station_names\":2"));
// Eisen hat je eine Liefer- (signal-input) und eine Abnahmestation
// (signal-output) — das sind nicht zwei Lieferstationen.
Check("network items: the name count stays inside the asked role",
    netProvide.Contains("\"name\":\"iron-plate\",\"stops\":6}"));

string netBoth = TrainTools.GetTrainNetworkItems(view, Options.Create(mcpOptions), role: "both");
Check("network items: both roles show both sides",
    netBoth.Contains("iron-ore") && netBoth.Contains("\"provide_stops\":6,\"request_stops\":3"));

string netAsk = TrainTools.GetTrainNetworkItems(view, Options.Create(mcpOptions), "iron-plate,tungsten-plate,iron-ore");
Check("network items: the filter answers found against missing",
    netAsk.Contains("\"missing\":[\"tungsten-plate\",\"iron-ore\"]") && netAsk.Contains("iron-plate"));
Check("network items: the filtered answer stays small", netAsk.Length < 400);

// --------------------------------------------------------------------------
// 17) Supply Chain Planner. Kleine Rezeptwelt mit den Faellen, an denen die
//     echte Pyanodons-Kette scheitert: Entsorgungsrezepte, eine Variante ohne
//     Technologie (T.U.R.D.), ein Zuchtkreislauf, ein Katalysator, ein Erz und
//     ein Item, das in mehreren Zweigen vorkommt.
// --------------------------------------------------------------------------
RecipeIo Io(string name, double amount = 1, string type = "item") => new RecipeIo { Name = name, Amount = amount, Type = type };
Dictionary<string, RecipeProto> scRecipes = new Dictionary<string, RecipeProto>(StringComparer.Ordinal);
void Recipe(string name, RecipeIo[] ing, RecipeIo[] prod, string category = "crafting", double energy = 1) =>
    scRecipes[name] = new RecipeProto {
        Name = name, Category = category, Categories = new List<string> { category }, EnergyRequired = energy,
        Ingredients = ing.ToList(), Products = prod.ToList()
    };
Recipe("goal", new[] { Io("left", 2), Io("right"), Io("plate", 4) }, new[] { Io("goal", 2) });
Recipe("left", new[] { Io("shared", 3) }, new[] { Io("left") });
Recipe("right", new[] { Io("shared"), Io("ore", 5) }, new[] { Io("right") });
Recipe("shared", new[] { Io("plate", 2), Io("mud") }, new[] { Io("shared") }, "crafting", 6);
Recipe("shared-turbo", new[] { Io("plate") }, new[] { Io("shared", 10) });
Recipe("shared-recycling", new[] { Io("goal") }, new[] { Io("shared") }, "recycling");
Recipe("plate", new[] { Io("ore") }, new[] { Io("plate") });
Recipe("mud", new[] { Io("water", 10, "fluid") }, new[] { Io("mud") });
Recipe("late", new[] { Io("plate") }, new[] { Io("late") });
Recipe("animal", new[] { Io("egg", 2), Io("plate") }, new[] { Io("animal") });
Recipe("egg", new[] { Io("animal") }, new[] { Io("egg", 4) });
Recipe("egg-starter", new[] { Io("plate", 50) }, new[] { Io("egg") });
Recipe("crystal", new[] { Io("lens"), Io("plate", 3) }, new[] { Io("crystal"), Io("lens") });
Recipe("spent-user", new[] { Io("spent-cell") }, new[] { Io("spent-user") });
Recipe("press", Array.Empty<RecipeIo>(), new[] { Io("press") });

Dictionary<string, TechProto> scTechs = new Dictionary<string, TechProto> {
    ["start"] = new TechProto { Name = "start", Packs = new List<RecipeIo> { Io("red") } },
    ["next"] = new TechProto { Name = "next", Prerequisites = new List<string> { "start" }, Packs = new List<RecipeIo> { Io("red") } },
    ["far"] = new TechProto { Name = "far", Prerequisites = new List<string> { "next" }, Packs = new List<RecipeIo> { Io("blue") } }
};
Dictionary<string, List<string>> scUnlockedBy = new Dictionary<string, List<string>> {
    ["left"] = new List<string> { "start" },
    ["right"] = new List<string> { "next" },
    ["late"] = new List<string> { "far" }
};
JsonElement scRecipeState = FdashJson.ToElement(new {
    researched = new[] { "start" },
    extra = new[] { "goal", "shared", "plate", "mud", "animal", "egg", "egg-starter", "crystal", "spent-user", "press" },
    locked = Array.Empty<string>()
});
RecipeIndex scIndex = new RecipeIndex(scRecipes);

SupplyWorld World(string[]? train = null, string[]? onSite = null, Dictionary<string, int>? machines = null,
        string[]? requests = null, string[]? later = null, JsonElement? recipeState = null) {
    Dictionary<string, int> running = machines ?? new Dictionary<string, int>();
    Func<string, int> machinesOf = r => running.TryGetValue(r, out int n) ? n : 0;
    TechGraph graph = new TechGraph(scTechs, FdashJson.ToElement(new { candidates = new[] { new { name = "next" } } }),
        new HashSet<string> { "start" });
    return new SupplyWorld {
        Index = scIndex,
        Availability = new RecipeAvailability(scIndex, scTechs, scUnlockedBy, graph, recipeState ?? scRecipeState, machinesOf),
        Provides = (train ?? Array.Empty<string>()).ToDictionary(x => x, _ => new TrainWare("item", 1)),
        Requests = (requests ?? Array.Empty<string>()).ToDictionary(x => x, x => new TrainWare(x.StartsWith("signal") ? "virtual-signal" : "item", 2)),
        OnSite = new HashSet<string>(onSite ?? Array.Empty<string>()),
        Later = new HashSet<string>(later ?? Array.Empty<string>()),
        MachinesOf = machinesOf,
        State = i => new ItemState(0, 0, running.TryGetValue(i, out int n) ? n : 0, 0),
        Mineable = new Dictionary<string, int> { ["ore"] = 0 },
        BurntFrom = new Dictionary<string, string> { ["spent-cell"] = "fresh-cell" },
        Crafters = new List<CrafterProto> {
            new CrafterProto { Name = "press-mk1", Categories = new List<string> { "crafting" }, Speed = 0.5, Item = "press" },
            new CrafterProto { Name = "press-mk2", Categories = new List<string> { "crafting" }, Speed = 2, Item = "press" },
            new CrafterProto { Name = "slow-unbuildable", Categories = new List<string> { "crafting" }, Speed = 0.1, Item = "unknown" }
        }
    };
}
SupplyPlanChain Chain(string target, double? rate = null, int id = 1) =>
    new SupplyPlanChain { Id = id, TargetItem = target, RecipeName = target, TargetPerMin = rate };
SupplyNode Find(List<SupplyNode> nodes, params string[] path) {
    SupplyNode? hit = null;
    foreach(string name in path) {
        hit = nodes.First(n => n.ItemName == name);
        nodes = hit.Children;
    }
    return hit!;
}

Check("planner: the recipe named like the item is the standard", scIndex.StandardOf("shared")?.Name == "shared");
Check("planner: a catalyst is not counted as output",
    RecipeIndex.NetOutput(scRecipes["crystal"], "lens") == 0 && RecipeIndex.NetOutput(scRecipes["crystal"], "crystal") == 1);

SupplyWorld plain = World(train: new[] { "plate", "water" });
Check("tier: researched recipe is available", plain.Availability.TierOf(scRecipes["left"]) == RecipeTier.Available);
Check("tier: reachable with the packs we have", plain.Availability.TierOf(scRecipes["right"]) == RecipeTier.Researchable);
Check("tier: needs a later science pack", plain.Availability.TierOf(scRecipes["late"]) == RecipeTier.OutOfReach);
Check("tier: a variant without technology is locked", plain.Availability.TierOf(scRecipes["shared-turbo"]) == RecipeTier.Locked);
Check("tier: a running machine proves the recipe is available",
    World(machines: new Dictionary<string, int> { ["shared-turbo"] = 1 }).Availability.TierOf(scRecipes["shared-turbo"]) == RecipeTier.Available);
Check("tier: a script can lock a researched recipe",
    World(recipeState: FdashJson.ToElement(new { researched = new[] { "start" }, extra = Array.Empty<string>(), locked = new[] { "left" } }))
        .Availability.TierOf(scRecipes["left"]) == RecipeTier.Locked);
RecipeProto secret = new RecipeProto { Name = "secret", Hidden = true, Products = new List<RecipeIo> { Io("secret") } };
Check("tier: a hidden recipe only counts when a machine runs it",
    plain.Availability.TierOf(secret) == RecipeTier.Locked
    && World(machines: new Dictionary<string, int> { ["secret"] = 1 }).Availability.TierOf(secret) == RecipeTier.Available);
RecipeAvailability guessed = World(recipeState: default(JsonElement)).Availability;
Check("tier: without mod data only the standard recipe is assumed available",
    !guessed.Exact && guessed.TierOf(scRecipes["shared"]) == RecipeTier.Available
    && guessed.TierOf(scRecipes["shared-turbo"]) == RecipeTier.Locked);

SupplyPlanChain goal = Chain("goal");
SupplyPlanner planner = new SupplyPlanner(plain);
BreakdownResult broken = planner.Breakdown(goal);
Check("breakdown: first place is expanded with the standard recipe",
    Find(goal.Nodes, "left", "shared").ChildRecipe == "shared" && Find(goal.Nodes, "left", "shared").Origin == SupplyOrigin.auto);
Check("breakdown: the second place stays a reference", Find(goal.Nodes, "right", "shared").ChildRecipe == null);
Check("breakdown: stops at what a train already delivers", Find(goal.Nodes, "plate").ChildRecipe == null);
Check("breakdown: ore is left to be mined", broken.Unresolved.SequenceEqual(new[] { "ore" }));

planner.Annotate(goal);
SupplyNodeState refState = Find(goal.Nodes, "right", "shared").State!;
Check("annotate: the reference points at the expanded place", refState.Status == "ref" && refState.RefPath == "0.0");
Check("annotate: train item", Find(goal.Nodes, "plate").State!.Status == "train");

BuildListResult list = planner.BuildList(new[] { goal });
BuildEntry EntryOf(BuildListResult r, string item) => r.Entries.First(e => e.Item == item);
Check("build list: every item once", list.Entries.Select(e => e.Item).Distinct().Count() == list.Entries.Count && list.Entries.Count == 6);
Check("build list: lowest level first", EntryOf(list, "mud").Level == 1 && list.Entries.Last().Item == "goal");
Check("build list: counts what waits for an item", EntryOf(list, "mud").Unlocks == 4 && EntryOf(list, "goal").Unlocks == 0);
Check("build list: sections",
    EntryOf(list, "mud").Section == "ready" && EntryOf(list, "shared").Section == "waiting"
    && EntryOf(list, "right").Section == "research" && EntryOf(list, "ore") is { Section: "ready", Reason: "mine" });
Check("build list: names the missing technology", EntryOf(list, "right").Variants[0].Techs.SequenceEqual(new[] { "next" }));

// On-site zaehlt wie am Zug, laufende Maschinen sind ein eigener Zustand.
BuildListResult withMud = new SupplyPlanner(World(new[] { "plate" }, onSite: new[] { "mud" })).BuildList(new[] { goal });
Check("build list: on-site items are not open and unblock others",
    withMud.Entries.All(e => e.Item != "mud") && EntryOf(withMud, "shared").Section == "ready");
BuildListResult running = new SupplyPlanner(World(new[] { "plate" }, machines: new Dictionary<string, int> { ["shared"] = 3 })).BuildList(new[] { goal });
Check("build list: running without a station is separate and not broken down",
    running.Supplies.Any(s => s.Item == "shared" && s.Supply == "running" && s.Machines == 3)
    && running.Entries.All(e => e.Item != "shared" && e.Item != "mud")
    && EntryOf(running, "left").Variants[0].LocalOnly.SequenceEqual(new[] { "shared" }));
Check("build list: a target that is delivered has nothing open",
    new SupplyPlanner(World(new[] { "goal" })).BuildList(new[] { goal }) is { Entries.Count: 0 } delivered && delivered.Chains[0].Status == "train");

// Handarbeit ueberlebt erneutes Zerlegen, auch unter einem Vorschlag.
SupplyNode chosen = Find(goal.Nodes, "left", "shared");
chosen.ChildRecipe = "shared-turbo";
chosen.Origin = SupplyOrigin.manual;
chosen.Children = SupplyPlanner.NodesFrom(scRecipes["shared-turbo"]);
SupplyNode own = Find(goal.Nodes, "right", "shared");
own.ChildRecipe = "shared";
own.Origin = SupplyOrigin.detached;
own.Children = SupplyPlanner.NodesFrom(scRecipes["shared"]);
planner.Breakdown(goal);
Check("breakdown again: manual choice below a suggestion is kept",
    Find(goal.Nodes, "left", "shared") is { ChildRecipe: "shared-turbo", Origin: SupplyOrigin.manual });
Check("breakdown again: the detached place keeps its own recipe",
    Find(goal.Nodes, "right", "shared") is { ChildRecipe: "shared", Origin: SupplyOrigin.detached });
BuildEntry twoWays = EntryOf(planner.BuildList(new[] { goal }), "shared");
Check("build list: one item planned with two recipes shows both",
    twoWays.Variants.Select(v => v.Recipe).OrderBy(x => x).SequenceEqual(new[] { "shared", "shared-turbo" }));

// Tier -> Ei -> Tier: ohne Startrezept waere das endlos.
SupplyPlanChain animal = Chain("animal");
new SupplyPlanner(plain).Breakdown(animal);
Check("breakdown: a breeding loop is entered through the starter recipe", Find(animal.Nodes, "egg").ChildRecipe == "egg-starter");
SupplyNode egg = Find(animal.Nodes, "egg");
egg.ChildRecipe = "egg";
egg.Origin = SupplyOrigin.manual;
egg.Children = SupplyPlanner.NodesFrom(scRecipes["egg"]);
BuildListResult loop = planner.BuildList(new[] { animal });
Check("build list: a manual loop ends and is reported", EntryOf(loop, "egg") is { Section: "ready", Level: 1 } eggEntry
    && eggEntry.Variants[0].Cycle.SequenceEqual(new[] { "animal" }));

BuildListResult spent = planner.BuildList(new[] { new SupplyPlanChain { Id = 2, TargetItem = "spent-user", RecipeName = "spent-user",
    Nodes = SupplyPlanner.NodesFrom(scRecipes["spent-user"]) } });
Check("build list: burnt results name their fuel", EntryOf(spent, "spent-cell") is { Reason: "burnt", Note: "fresh-cell" });

BuildListResult lateList = planner.BuildList(new[] { new SupplyPlanChain { Id = 4, TargetItem = "x", RecipeName = "",
    Nodes = new List<SupplyNode> { new SupplyNode { ItemName = "late" }, new SupplyNode { ItemName = "left" }, new SupplyNode { ItemName = "nothing" } } } });
Check("build list: says why an item has no recipe",
    EntryOf(lateList, "late").Reason == "unreachable" && EntryOf(lateList, "left").Reason == "unplanned"
    && EntryOf(lateList, "nothing").Reason == "no_recipe");

// 10 goal/min = 5 Crafts: left 10, right 5, shared 30 + 5, mud 35, ore 25.
SupplyPlanChain ratedChain = Chain("goal", 10);
planner.Breakdown(ratedChain);
BuildListResult rated = planner.BuildList(new[] { ratedChain });
Check("rates: demand adds up over references",
    EntryOf(rated, "left").RequiredPerMin == 10 && EntryOf(rated, "shared").RequiredPerMin == 35
    && EntryOf(rated, "mud").RequiredPerMin == 35 && EntryOf(rated, "ore").RequiredPerMin == 25);
Check("rates: extra demand on the train network",
    rated.Supplies.First(s => s.Item == "plate").RequiredPerMin == 20 + 70);
MachineEstimate? est = EntryOf(rated, "shared").Variants[0].Machines;
Check("rates: machines from the smallest building we can build",
    est is { Building: "press-mk1", Measured: false } && Math.Abs(est.Count - 35 * 6 / 60.0 / 0.5) < 1e-9);
Check("rates: none without a target", EntryOf(list, "shared").RequiredPerMin == null);
SupplyPlanChain crystal = Chain("crystal", 6, 3);
planner.Breakdown(crystal);
Check("rates: a returned catalyst is not consumed",
    EntryOf(planner.BuildList(new[] { crystal }), "lens").RequiredPerMin is null or 0);

BuildListResult asked = new SupplyPlanner(World(new[] { "plate" }, onSite: new[] { "mud" }, later: new[] { "left" },
    requests: new[] { "left", "plate", "mud", "signal-x" })).BuildList(new[] { goal });
Check("requested: only real wares nobody delivers",
    asked.Requested.Count == 1 && asked.Requested[0] is { Item: "left", Later: true, Planned: true, Stations: 2 });

// Der Fall aus dem echten Save: eine neue Technologie wurde per Mod-Update vor
// eine laengst erforschte gehaengt.
Dictionary<string, TechProto> inserted = new Dictionary<string, TechProto> {
    ["new-in-between"] = Tech("new-in-between"),
    ["pack"] = Tech("pack", "new-in-between"),
    ["after"] = Tech("after", "pack")
};
Check("tech: a prerequisite of a candidate is researched even if its own is not",
    new TechGraph(inserted, FdashJson.ToElement(new { candidates = new[] { new { name = "new-in-between" }, new { name = "after" } } }))
        .IsResearched("pack"));

// --------------------------------------------------------------------------
// 18) Stations-Blueprints. Der Block muss im Spiel ohne Nacharbeit laufen: ein
// falscher Stationsname oder ein Zug ohne Ziel faellt erst nach dem Bauen auf.
// --------------------------------------------------------------------------
static string Load(string ware) => ware + "[virtual-signal=signal-input]";
static string Unload(string ware) => ware + "[virtual-signal=signal-output]";
static object Group(int trains, string load, string unload, params string[] cars) => new {
    trains, cars = cars.Length > 0 ? cars : new[] { "locomotive", "cargo-wagon" }, fuel = "raw-fiber", interrupts = 1,
    records = new object[] {
        new { station = load, wait_conditions = new[] { new { type = "full", compare_type = "and" } } },
        new { station = unload, wait_conditions = new[] { new { type = "empty", compare_type = "and" } } }
    }
};
TrainGroupIndex bpGroups = new TrainGroupIndex(FdashJson.ToElement(new {
    groups = new Dictionary<string, object> {
        ["[item=steel]"] = Group(4, Load("[item=steel]"), Unload("[recipe=steel-from-barrels]")),
        ["[item=coal]"] = Group(2, Load("[item=coal]"), Unload("[item=coal]")),
        ["[fluid=steam]150°C"] = Group(1, Load("[fluid=steam]150°C"), Unload("[fluid=steam]150°C"), "locomotive", "fluid-wagon"),
        ["[fluid=steam]500°C"] = Group(3, Load("[fluid=steam]500°C"), Unload("[fluid=steam]500°C"), "locomotive", "fluid-wagon"),
        ["[item=long]"] = Group(1, Load("[item=long]"), Unload("[item=long]"), "locomotive", "cargo-wagon", "cargo-wagon"),
        ["[item=slag]"] = Group(1, Load("[item=slag]"), Unload("[item=slag]"))
    },
    // Eine leere Lua-Tabelle kommt als {} an.
    interrupt_sets = new object[] { new object[] { new { name = "refuel", conditions = new { },
        targets = new object[] { new { station = "depot", wait_conditions = new { } } }, inside_interrupt = true } } }
}));
Dictionary<string, int> bpStations = new Dictionary<string, int> {
    [Load("[item=steel]")] = 1, [Unload("[recipe=steel-from-barrels]")] = 4, [Load("[item=coal]")] = 2, [Unload("[item=coal]")] = 2,
    [Load("[fluid=steam]150°C")] = 1, [Load("[fluid=steam]500°C")] = 1, [Unload("[fluid=steam]500°C")] = 3,
    [Load("[item=long]")] = 1, [Load("[item=slag]")] = 1, [Unload("[item=slag]")] = 1, [Unload("[item=gear]")] = 1, [Load("[item=bolt]")] = 1, ["depot"] = 1
};
StationBlockPlanner bpPlanner = new StationBlockPlanner(bpGroups, bpStations, new HashSet<string> { "mud" });
static RecipeProto BpRecipe(string name, string[] products, params string[] ingredients) {
    static RecipeIo Io(string n) => n.StartsWith('~') ? new RecipeIo { Name = n[1..], Type = "fluid" } : new RecipeIo { Name = n };
    return new RecipeProto { Name = name, Products = products.Select(Io).ToList(), Ingredients = ingredients.Select(Io).ToList() };
}
static BlockStation StationOf(StationBlockPlan p, string key) => p.Stations.First(s => s.Key == key);
static JsonObject BlueprintOf(StationBlockPlan p) => BlueprintCodec.Decode(p.Blueprint!)["blueprint"]!.AsObject();
static List<JsonObject> EntitiesOf(JsonObject bp, string name) =>
    bp["entities"]!.AsArray().Select(e => e!.AsObject()).Where(e => (string)e["name"]! == name).ToList();

StationBlockPlan gear = bpPlanner.Plan(BpRecipe("gear", new[] { "slag", "gear" }, "coal", "steel", "~steam", "bolt", "mud", "unknown"), "gear", new StationBlockOptions());
Check("blueprint: main product first, then fluids, then items",
    gear.Stations.Select(s => s.Key).SequenceEqual(new[] { "deliver:gear", "deliver:slag", "request:steam", "request:coal", "request:steel", "request:bolt", "request:mud", "request:unknown" }));
Check("blueprint: uses the stop the trains really go to", StationOf(gear, "request:steel").Station == Unload("[recipe=steel-from-barrels]"));
Check("blueprint: the busiest variant wins, the others stay selectable",
    StationOf(gear, "request:steam").Station == Unload("[fluid=steam]500°C") && StationOf(gear, "request:steam").Choices.Count == 2);
Check("blueprint: on-site wares get no station", StationOf(gear, "request:mud") is { OnSite: true, Included: false, Train: false });
Check("blueprint: no train without a supplier", StationOf(gear, "request:unknown") is { Included: true, Train: false, NoTrain: "no_supplier" });
Check("blueprint: delivering stations never bring a train, even with consumers waiting",
    gear.Stations.Where(s => s.Role == BlockStation.Deliver).All(s => s is { Included: true, Train: false, NoTrain: "delivery" }));
Check("blueprint: trains longer than the module stay out",
    StationOf(bpPlanner.Plan(BpRecipe("x", new[] { "new" }, "long"), null, new StationBlockOptions()), "request:long") is { Train: false, NoTrain: "long_train" });

JsonObject gearBp = BlueprintOf(gear);
JsonArray gearEntities = gearBp["entities"]!.AsArray();
Check("blueprint: stops are stacked from the bottom up",
    EntitiesOf(gearBp, "train-stop").Select(e => (double)e["position"]!["y"]!).SequenceEqual(new double[] { 47, 55, 61, 69, 77, 85, 93 }));
Check("blueprint: entity numbers are unique and wires point at them",
    gearEntities.Select((e, i) => (int)e!["entity_number"]! == i + 1).All(ok => ok)
    && gearBp["wires"]!.AsArray().All(w => (int)w![0]! >= 1 && (int)w[0]! <= gearEntities.Count && (int)w[2]! >= 1 && (int)w[2]! <= gearEntities.Count));
Check("blueprint: it also snaps to rail rings that are half a cell off",
    (bool)gearBp["absolute-snapping"]! && (int)gearBp["snap-to-grid"]!["x"]! == 64 && (int)gearBp["snap-to-grid"]!["y"]! == 64);
Check("blueprint: nothing is placed twice",
    gearEntities.Select(e => ((string)e!["name"]!, (double)e["position"]!["x"]!, (double)e["position"]!["y"]!, e["direction"]?.ToJsonString())).Distinct().Count() == gearEntities.Count);

static int PowerNetworks(JsonObject bp) {
    HashSet<int> open = EntitiesOf(bp, "medium-electric-pole").Select(e => (int)e["entity_number"]!).ToHashSet();
    List<(int A, int B)> copper = bp["wires"]!.AsArray().Where(w => (int)w![1]! == 5 && (int)w[3]! == 5).Select(w => ((int)w![0]!, (int)w[2]!)).ToList();
    int networks = 0;
    while(open.Count > 0) {
        networks++;
        Queue<int> queue = new Queue<int>(new[] { open.First() });
        open.Remove(queue.Peek());
        while(queue.Count > 0) {
            int id = queue.Dequeue();
            foreach((int a, int b) in copper) {
                int other = a == id ? b : b == id ? a : 0;
                if(other != 0 && open.Remove(other)) queue.Enqueue(other);
            }
        }
    }
    return networks;
}
Check("blueprint: all poles share one network", PowerNetworks(gearBp) == 1);

JsonArray gearSchedules = gearBp["schedules"]!.AsArray();
JsonNode ScheduleOf(string group) => gearSchedules.First(s => (string)s!["schedule"]!["group"]! == group)!["schedule"]!;
Check("blueprint: one schedule per train, each on its own locomotive",
    gear.Trains == 4 && gearSchedules.Count == 4 && EntitiesOf(gearBp, "locomotive").Count == 4
    && gearSchedules.Select(s => (int)s!["locomotives"]![0]!).Distinct().Count() == 4);
Check("blueprint: an existing group keeps its schedule",
    ScheduleOf("[item=steel]")["records"]!.AsArray().Select(r => (string)r!["station"]!)
        .SequenceEqual(new[] { Load("[item=steel]"), Unload("[recipe=steel-from-barrels]") }));
Check("blueprint: a new group gets the usual schedule and interrupts",
    ScheduleOf("[item=bolt]")["records"]!.AsArray().Select(r => (string)r!["station"]!).SequenceEqual(new[] { Load("[item=bolt]"), Unload("[item=bolt]") })
    && (string)ScheduleOf("[item=bolt]")["interrupts"]![0]!["name"]! == "refuel");
Check("blueprint: empty Lua tables become lists",
    ScheduleOf("[item=bolt]")["interrupts"]![0]!["conditions"] is JsonArray { Count: 0 }
    && ScheduleOf("[item=bolt]")["interrupts"]![0]!["targets"]![0]!["wait_conditions"] is JsonArray { Count: 0 });
Check("blueprint: fluids travel in fluid wagons", EntitiesOf(gearBp, "fluid-wagon").Count == 1 && EntitiesOf(gearBp, "cargo-wagon").Count == 3);

StationBlockPlan custom = bpPlanner.Plan(BpRecipe("gear", new[] { "gear" }, "coal", "~steam", "mud"), "gear", new StationBlockOptions {
    Trains = false,
    Include = new Dictionary<string, bool> { ["request:mud"] = true, ["request:coal"] = false },
    Names = new Dictionary<string, string> { ["request:steam"] = Unload("[fluid=steam]150°C"), ["deliver:gear"] = "made up" }
});
Check("blueprint: options change stations and names, but never to an unknown name",
    StationOf(custom, "request:mud").Included && !StationOf(custom, "request:coal").Included
    && StationOf(custom, "request:steam").Station == Unload("[fluid=steam]150°C") && StationOf(custom, "deliver:gear").Station == Load("[item=gear]"));
StationBlockPlan Recalled(RecipeProto recipe, StationBlockOptions options, string ware, WareChoice choice) {
    options.Remembered = new Dictionary<string, WareChoice> { [ware] = choice };
    return bpPlanner.Plan(recipe, null, options);
}
Check("remembered: the last station and name of a ware come back, this request still wins",
    StationOf(Recalled(BpRecipe("gear", new[] { "gear" }, "coal"), new StationBlockOptions(), "request:coal", new WareChoice(Include: false)), "request:coal") is { Included: false }
    && StationOf(Recalled(BpRecipe("gear", new[] { "gear" }, "coal"), new StationBlockOptions { Include = new Dictionary<string, bool> { ["request:coal"] = true } },
        "request:coal", new WareChoice(Include: false)), "request:coal") is { Included: true }
    && StationOf(Recalled(BpRecipe("gear", new[] { "gear" }, "mud"), new StationBlockOptions(), "request:mud", new WareChoice(Include: true)), "request:mud") is { Included: true }
    && StationOf(Recalled(BpRecipe("gear", new[] { "gear" }, "~steam"), new StationBlockOptions(), "request:steam", new WareChoice(Station: Unload("[fluid=steam]150°C"))), "request:steam").Station == Unload("[fluid=steam]150°C"));
RecipeProto steamy = new RecipeProto { Name = "steamy", Products = { new RecipeIo { Name = "gear" } }, Ingredients = { new RecipeIo { Name = "steam", Type = "fluid", MinTemperature = 500 } } };
StationBlockPlan twoTrains = Recalled(BpRecipe("gear", new[] { "gear" }, "coal"), new StationBlockOptions {
    TrainCounts = new Dictionary<string, int> { ["request:coal"] = 2, ["deliver:gear"] = 2 }
}, "request:coal", new WareChoice(Trains: 1));
JsonObject twoBp = BlueprintOf(twoTrains);
JsonObject coalStop = EntitiesOf(twoBp, "train-stop").Single(e => (string)e["station"]! == StationOf(twoTrains, "request:coal").Station);
Check("trains: two per ware raise the limit of its station, the second one waits behind the first",
    twoTrains.Trains == 2 && (int)coalStop["manual_trains_limit"]! == 2 && StationOf(twoTrains, "deliver:gear").TrainsPerStop == 1
    && EntitiesOf(twoBp, "locomotive").Select(e => (double)e["position"]!["x"]! - (double)coalStop["position"]!["x"]!).Order().SequenceEqual(new[] { 3.0, 17.0 })
    && twoBp["schedules"]!.AsArray().Count == 2 && twoBp["stock_connections"]!.AsArray().Count == 4);
Check("trains: the number is remembered per ware and stays within what fits",
    StationOf(Recalled(BpRecipe("gear", new[] { "gear" }, "coal"), new StationBlockOptions(), "request:coal", new WareChoice(Trains: 2)), "request:coal").TrainsPerStop == 2
    && StationOf(Recalled(BpRecipe("gear", new[] { "gear" }, "coal"), new StationBlockOptions(), "request:coal", new WareChoice(Trains: 9)), "request:coal").TrainsPerStop == 2
    && StationOf(Recalled(BpRecipe("gear", new[] { "gear" }, "long"), new StationBlockOptions(), "request:long", new WareChoice(Trains: 2)), "request:long").TrainsPerStop == 1);
Check("remembered: a station with the wrong temperature is not taken over",
    StationOf(Recalled(steamy, new StationBlockOptions(), "request:steam", new WareChoice(Station: Unload("[fluid=steam]150°C"))), "request:steam").Station == Unload("[fluid=steam]500°C"));

// Die Lampe an der Lieferstation leuchtet, sobald die Schaltung einen Zug hereinlaesst.
static bool ReadyLamps(StationBlockPlan p, int expected) {
    JsonObject bp = BlueprintOf(p);
    List<JsonObject> stops = EntitiesOf(bp, "train-stop"), lamps = EntitiesOf(bp, "small-lamp").Where(l => (string?)l["control_behavior"]?["circuit_condition"]?["first_signal"]?["name"] == "signal-T").ToList();
    double At(JsonObject e, string axis) => (double)e["position"]![axis]!;
    return lamps.Count == expected && lamps.All(l => stops.Any(s => ((string)s["station"]!).EndsWith("[virtual-signal=signal-input]", StringComparison.Ordinal)
        && At(l, "x") == At(s, "x") - 1.5 && At(l, "y") == At(s, "y") - 0.5
        && bp["wires"]!.AsArray().Any(w => (int)w![0]! == (int)l["entity_number"]! && (int)w[1]! == 2 && (int)w[2]! == (int)s["entity_number"]! && (int)w[3]! == 2)));
}
Check("blueprint: every delivering station has a lamp for a full load", ReadyLamps(gear, 2)
    && ReadyLamps(bpPlanner.Plan(BpRecipe("mix", new[] { "gear", "~gas" }, "coal"), null, new StationBlockOptions()), 2));

Check("blueprint: without trains there are no schedules either",
    custom.Trains == 0 && BlueprintOf(custom)["schedules"] == null && EntitiesOf(BlueprintOf(custom), "locomotive").Count == 0);

StationBlockPlan crowded = bpPlanner.Plan(BpRecipe("big", new[] { "p" }, Enumerable.Range(1, 11).Select(i => "i" + i).ToArray()), null, new StationBlockOptions());
Check("blueprint: too many stations are refused", crowded is { Error: "too_many_stations", Blueprint: null });
StationBlockPlan full = bpPlanner.Plan(BpRecipe("big", new[] { "p" }, Enumerable.Range(1, 10).Select(i => "i" + i).ToArray()), null, new StationBlockOptions());
Check("blueprint: eleven stations fit into the cell", crowded.MaxStations == 11 && full.Error == null && PowerNetworks(BlueprintOf(full)) == 1
    && EntitiesOf(BlueprintOf(full), "train-stop").Min(e => (double)e["position"]!["y"]!) == 13);

StationBlockPlan blind = new StationBlockPlanner(TrainGroupIndex.Empty, bpStations, new HashSet<string>())
    .Plan(BpRecipe("gear", new[] { "gear" }, "coal", "~steam"), null, new StationBlockOptions());
Check("blueprint: an older mod still gives a block, marked as a guess",
    !blind.TrainDataKnown && blind.Blueprint != null && StationOf(blind, "request:coal").Station == Unload("[item=coal]")
    && StationOf(blind, "request:steam").Station == Unload("[fluid=steam]500°C"));

Check("blueprint: the string survives a round trip",
    JsonNode.DeepEquals(BlueprintCodec.Decode(BlueprintCodec.Encode(gearBp)), gearBp) && gear.Blueprint!.StartsWith("0eN"));
bool unsafeRejected = false;
try { RconSnapshotSource.RequireBlueprintString("0abc') game.print('x"); } catch(ArgumentException) { unsafeRejected = true; }
Check("blueprint: only base64 may reach the console",
    unsafeRejected && RconSnapshotSource.RequireBlueprintString(gear.Blueprint!) == gear.Blueprint);

// --------------------------------------------------------------------------
// 19) Blocks mit Maschinen. Ob ein Block laeuft, zeigt nur das Spiel; hier geht
// es um das, was ihn sicher kaputt macht: Teile uebereinander, abgeschnittene
// Belts, Maschinen ohne Strom.
// --------------------------------------------------------------------------
static LogisticProto Part(string name, string type, int distance = 0, double rotation = 0, double radius = 0, double wire = 0) => new LogisticProto {
    Name = name, Type = type, Item = name, ItemsPerSecond = 15, MaxDistance = distance, RotationSpeed = rotation, SupplyRadius = radius, WireDistance = wire
};
static FluidBoxProto PipeBox(string kind, double x, double y, int direction) => new FluidBoxProto {
    Kind = kind, Connections = new List<FluidConnectionProto> { new FluidConnectionProto { X = x, Y = y, Direction = direction, Flow = kind } }
};
static CrafterProto Works(string name, int size, string energy, params FluidBoxProto[] boxes) => new CrafterProto {
    Name = name, Item = name, Width = size, Height = size, Speed = 1, Categories = new List<string> { "crafting" }, FluidBoxes = boxes.ToList(),
    Energy = new EnergyProto { Type = energy, UsageW = 100_000, FuelCategories = energy == "burner" ? new List<string> { "chemical" } : new List<string>() }
};
static CrafterProto Sink(string name, int size, string category) => new CrafterProto {
    Name = name, Item = name, Type = "furnace", Width = size, Height = size, Speed = 5, Categories = new List<string> { category }
};
static RecipeProto BlockRecipe(string name, double seconds, RecipeIo[] products, params RecipeIo[] ingredients) => new RecipeProto {
    Name = name, EnergyRequired = seconds, Category = "crafting", Categories = new List<string> { "crafting" },
    Products = products.ToList(), Ingredients = ingredients.ToList()
};
static RecipeIo Solid(string name, double amount) => new RecipeIo { Name = name, Amount = amount };
static RecipeIo Liquid(string name, double amount) => new RecipeIo { Name = name, Type = "fluid", Amount = amount };
static RecipeProto Void(string ware, string category, bool fluid) => new RecipeProto {
    Name = ware + "-void", Category = category, EnergyRequired = 1, Hidden = true, Ingredients = new List<RecipeIo> { fluid ? Liquid(ware, 20000) : Solid(ware, 1) }
};
ProductionCatalog blockCatalog = new ProductionCatalog {
    Crafters = new List<CrafterProto> {
        Works("plant", 5, "electric", PipeBox("input", -1, -2, 0), PipeBox("input", 1, -2, 0), PipeBox("output", 0, 2, 8)),
        Works("stove", 3, "burner"),
        Sink("py-burner", 3, "py-incineration"), Sink("py-gas-vent", 1, "py-venting"), Sink("py-sinkhole", 3, "py-runoff")
    },
    Logistics = new[] {
        Part("transport-belt", "transport-belt"), Part("underground-belt", "underground-belt", 5), Part("splitter", "splitter"), Part("pipe-to-ground", "pipe-to-ground", 10),
        Part("inserter", "inserter", rotation: 0.014), Part("long-handed-inserter", "inserter", rotation: 0.02), Part("fast-inserter", "inserter", rotation: 0.04),
        Part("medium-electric-pole", "electric-pole", radius: 3.5, wire: 9)
    }.ToDictionary(p => p.Name),
    Modules = new Dictionary<string, ModuleProto>(),
    Items = new Dictionary<string, ItemProto> { ["coal"] = new ItemProto { Name = "coal", FuelValue = 4_000_000, FuelCategories = new List<string> { "chemical" }, Burnt = "ash" } },
    Fluids = new Dictionary<string, FluidProto>(),
    Recipes = new[] { Void("gravel", "py-incineration", false), Void("ash", "py-incineration", false), Void("gas", "py-venting", true) }.ToDictionary(r => r.Name),
    CanBuild = name => name != "stove"
};
StationBlockPlanner blockPlanner = new StationBlockPlanner(bpGroups, bpStations, new HashSet<string> { "brine" }, blockCatalog);
static (double W, double H) FootprintOf(JsonObject e) {
    (double w, double h) = (string)e["name"]! switch {
        "plant" => (5, 5), "stove" or "py-burner" or "py-sinkhole" or "storage-tank" or "py-ze" or "well" or "digger" or "washer" or "reactor" => (3, 3), "wpu-mk01" => (6, 6),
        "splitter" => (2, 1), "pump" or "arithmetic-combinator" or "decider-combinator" or "selector-combinator" => (1, 2),
        "train-stop" or "straight-rail" => (2, 2), _ => (1, 1)
    };
    return (int)(e["direction"] ?? 0)! % 8 == 4 ? (h, w) : (w, h);
}
static List<(int X, int Y)> TilesOf(JsonObject e) {
    (double w, double h) = FootprintOf(e);
    int left = (int)Math.Round((double)e["position"]!["x"]! - w / 2), top = (int)Math.Round((double)e["position"]!["y"]! - h / 2);
    return Enumerable.Range(0, (int)w).SelectMany(x => Enumerable.Range(0, (int)h).Select(y => (left + x, top + y))).ToList();
}
// Nennt den ersten Fehler, null wenn alles passt.
static string? BlockFault(StationBlockPlan plan, string building) {
    if(plan.Blueprint == null) return "no blueprint: " + plan.Error + " " + plan.Production?.Failure;
    JsonObject bp = BlueprintOf(plan);
    List<JsonObject> all = bp["entities"]!.AsArray().Select(e => e!.AsObject())
        .Where(e => !((string)e["name"]!).Contains("rail") && e["orientation"] == null).ToList();
    Dictionary<(int X, int Y), JsonObject> at = new Dictionary<(int, int), JsonObject>();
    foreach(JsonObject e in all) foreach((int, int) t in TilesOf(e)) if(!at.TryAdd(t, e)) return $"{e["name"]} on {at[t]["name"]} at {t}";
    if(PowerNetworks(bp) != 1) return "power networks";
    string NameAt((int, int) t) => at.TryGetValue(t, out JsonObject? e) ? (string)e["name"]! : "";
    (int X, int Y) Step((int X, int Y) t, int dir, int n = 1) => (t.X + n * new[] { 0, 1, 0, -1 }[dir], t.Y + n * new[] { -1, 0, 1, 0 }[dir]);
    int DirOf(JsonObject e) => (int)(e["direction"] ?? 0)! / 4;
    bool IsBelt((int, int) t) => NameAt(t) is "transport-belt" or "underground-belt" or "splitter";

    List<(double X, double Y)> poles = EntitiesOf(bp, "medium-electric-pole").Select(e => ((double)e["position"]!["x"]!, (double)e["position"]!["y"]!)).ToList();
    foreach(JsonObject e in all.Where(e => (string)e["name"]! == building || ((string)e["name"]!).EndsWith("inserter") && (string)e["name"]! != "burner-inserter")) {
        if(building == "stove" && (string)e["name"]! == building) continue;
        (double w, double h) = FootprintOf(e);
        if(!poles.Any(p => Math.Abs(p.X - (double)e["position"]!["x"]!) < 3.5 + w / 2 && Math.Abs(p.Y - (double)e["position"]!["y"]!) < 3.5 + h / 2)) return $"no power for {e["name"]} at {e["position"]}";
    }

    // Von allen Anfaengen aus den Belts folgen und merken, wo Ware ankommt.
    HashSet<(int, int)> Flood(IEnumerable<(int X, int Y)> starts) {
        HashSet<(int, int)> seen = new HashSet<(int, int)>();
        Stack<(int X, int Y)> open = new Stack<(int, int)>(starts.Where(IsBelt));
        while(open.Count > 0) {
            (int X, int Y) t = open.Pop();
            if(!seen.Add(t)) continue;
            JsonObject e = at[t];
            int dir = DirOf(e);
            if((string)e["name"]! == "splitter") foreach((int, int) half in TilesOf(e)) open.Push(half);
            (int X, int Y) next = Step(t, dir);
            if((string?)e["type"] == "input") {
                int far = Enumerable.Range(1, 5).FirstOrDefault(n => NameAt(Step(t, dir, n)) == "underground-belt" && (string?)at[Step(t, dir, n)]["type"] == "output" && DirOf(at[Step(t, dir, n)]) == dir);
                if(far == 0) continue;
                next = Step(t, dir, far);
            }
            if(IsBelt(next) && DirOf(at[next]) != (dir + 2) % 4) open.Push(next);
        }
        return seen;
    }
    List<(int X, int Y, bool Load)> hands = new List<(int, int, bool)>();
    // Wo die Inserter der Stationen ablegen und abholen.
    List<(int X, int Y)> fed = new List<(int, int)>();
    HashSet<(int X, int Y)> fetched = new HashSet<(int, int)>();
    foreach(JsonObject e in all.Where(e => ((string)e["name"]!).EndsWith("inserter"))) {
        int dir = DirOf(e), reach = (string)e["name"]! == "long-handed-inserter" ? 2 : 1;
        (int X, int Y) here = TilesOf(e)[0], grab = Step(here, dir, reach), drop = Step(here, (dir + 2) % 4, reach);
        if(NameAt(drop) == building) hands.Add((grab.X, grab.Y, true));
        if(NameAt(grab) == building) hands.Add((drop.X, drop.Y, false));
        if(IsBelt(drop) && NameAt(grab) != building) fed.Add(drop);
        if(IsBelt(grab) && NameAt(drop) != building) fetched.Add(grab);
    }
    if(hands.Count == 0) return "no inserters";
    foreach(JsonObject e in all.Where(e => (string)e["name"]! == "underground-belt")) {
        int dir = (string?)e["type"] == "input" ? DirOf(e) : (DirOf(e) + 2) % 4;
        (int X, int Y) here = TilesOf(e)[0];
        JsonObject? other = Enumerable.Range(1, 9).Select(n => Step(here, dir, n)).Where(t => NameAt(t) == "underground-belt" && DirOf(at[t]) % 2 == dir % 2).Select(t => at[t]).FirstOrDefault();
        if(other == null || (string?)other["type"] == (string?)e["type"]) return $"underground at {here} has no other end";
    }
    HashSet<(int, int)> supplied = Flood(fed);
    foreach((int x, int y, bool load) in hands.Where(h => h.Load)) if(!supplied.Contains((x, y))) return $"belt at {x},{y} gets nothing";
    foreach((int x, int y, bool load) in hands.Where(h => !h.Load)) {
        HashSet<(int X, int Y)> ends = Flood(new[] { (x, y) });
        bool station = ends.Any(fetched.Contains), burner = ends.Any(t => NameAt(Step(t, 3, 2)) == "py-burner" || NameAt(Step(t, 1, 2)) == "py-burner");
        if(!station && !burner) return $"output at {x},{y} leads nowhere";
    }
    return null;
}
static int CountOf(StationBlockPlan p, string name) => EntitiesOf(BlueprintOf(p), name).Count;

RecipeProto simple = BlockRecipe("plain", 2, new[] { Solid("gear", 1) }, Solid("steel", 2), Solid("coal", 1), Liquid("steam", 50));
StationBlockPlan plainBlock = blockPlanner.Plan(simple, null, new StationBlockOptions { Machines = 6 });
Check("block: machines, belts and power fit together", BlockFault(plainBlock, "plant") == null && CountOf(plainBlock, "plant") == 6);
Check("block: stations and trains come along", plainBlock.Trains == 3 && plainBlock.Production is { Ok: true, Building: "plant", Load: 1 }
    && EntitiesOf(BlueprintOf(plainBlock), "train-stop").Count == 4);
Check("block: the flows add up", plainBlock.Production!.Flows.First(f => f.Item == "steel").PerMin == 360 && plainBlock.Production.Flows.First(f => f.Item == "gear").PerMin == 180);
Check("block: the same request gives the same block",
    blockPlanner.Plan(simple, null, new StationBlockOptions { Machines = 6 }).Blueprint == plainBlock.Blueprint);
Check("block: every size either works or says why", Enumerable.Range(1, 20).All(n => {
    StationBlockPlan p = blockPlanner.Plan(simple, null, new StationBlockOptions { Machines = n });
    return p.Production!.Ok ? BlockFault(p, "plant") == null && CountOf(p, "plant") == n : p is { Error: "no_layout", Blueprint: null };
}));
StationBlockPlan tooMany = blockPlanner.Plan(simple, null, new StationBlockOptions { Machines = 200 });
Check("block: too many machines are refused", tooMany is { Error: "no_layout", Blueprint: null } && tooMany.Production!.Failure != null);

StationBlockPlan PlanMost(RecipeProto recipe, int wide, int high) =>
    blockPlanner.Plan(recipe, null, new StationBlockOptions { Most = true, CellsWide = wide, CellsHigh = high });
Dictionary<(int, int), StationBlockPlan> packed = new[] { (1, 1), (1, 2), (2, 1), (2, 2) }.ToDictionary(s => s, s => PlanMost(simple with { EnergyRequired = 20 }, s.Item1, s.Item2));
Check("dense: as many machines as possible, in every block size", packed.All(p => BlockFault(p.Value, "plant") == null
    && CountOf(p.Value, "plant") == p.Value.Production!.Machines));
Check("dense: more room holds more machines", packed[(1, 1)].Production!.Machines >= tooMany.Production!.Fits
    && packed[(1, 2)].Production!.Machines > packed[(1, 1)].Production!.Machines && packed[(2, 2)].Production!.Machines > packed[(2, 1)].Production!.Machines);
Check("dense: the flows belong to the machines that were placed", packed.Values.All(p =>
    Math.Abs(p.Production!.Flows.First(f => f.Item == "steel").PerMin - 6 * p.Production.Machines) < 1e-6));
Check("dense: everything stays on the free ground of the cells", packed.All(p => BlueprintOf(p.Value)["entities"]!.AsArray().Select(e => e!.AsObject())
    .Where(e => (string)e["name"]! is "plant" or "inserter" or "long-handed-inserter").All(e => {
        (double w, double h) = FootprintOf(e);
        double x = (double)e["position"]!["x"]!, y = (double)e["position"]!["y"]!;
        return x - w / 2 >= 8 && y - h / 2 >= 8 && x + w / 2 <= p.Key.Item1 * 128 - 8 && y + h / 2 <= p.Key.Item2 * 128 - 8;
    })));
Check("dense: stations are stacked upwards from the lower left cell", EntitiesOf(BlueprintOf(packed[(2, 2)]), "train-stop") is var stacked
    && stacked.All(e => (double)e["position"]!["x"]! < 128) && stacked.Max(e => (double)e["position"]!["y"]!) == 128 + 93);

// Mehr feste Zutaten, als Belts an eine Maschine passen: alle fahren gemischt im Kreis, jede hinter ihrer Sperre.
static string? RingFault(StationBlockPlan plan, string building, int rings, params string[] items) {
    JsonObject bp = BlueprintOf(plan);
    Dictionary<int, JsonObject> byId = bp["entities"]!.AsArray().Select(e => e!.AsObject()).ToDictionary(e => (int)e["entity_number"]!);
    Dictionary<(int X, int Y), JsonObject> at = new Dictionary<(int, int), JsonObject>();
    foreach(JsonObject e in byId.Values.Where(e => (string)e["name"]! is "transport-belt" or "underground-belt" || (string)e["name"]! == building)) foreach((int, int) t in TilesOf(e)) at[t] = e;
    (int X, int Y) Step((int X, int Y) t, int dir, int n = 1) => (t.X + n * new[] { 0, 1, 0, -1 }[dir], t.Y + n * new[] { -1, 0, 1, 0 }[dir]);
    int DirOf(JsonObject e) => (int)(e["direction"] ?? 0)! / 4;
    // Eine Sperre und die Belts, die fuer sie zaehlen, haengen an einem Kabel fuer sich.
    ILookup<int, int> wires = bp["wires"]!.AsArray().Select(w => w!.AsArray().Select(x => (int)x!).ToArray()).Where(w => w[1] == 1 && w[3] == 1)
        .SelectMany(w => new[] { (w[0], w[2]), (w[2], w[0]) }).ToLookup(w => w.Item1, w => w.Item2);
    List<(string Item, int Limit, (int X, int Y) Onto, int Side)> gates = new List<(string, int, (int, int), int)>();
    foreach(JsonObject gate in byId.Values.Where(e => (string)e["name"]! == "transport-belt" && (bool?)e["control_behavior"]?["circuit_enabled"] == true)) {
        JsonNode condition = gate["control_behavior"]!["circuit_condition"]!;
        (int X, int Y) onto = Step(TilesOf(gate)[0], DirOf(gate));
        HashSet<int> net = new HashSet<int> { (int)gate["entity_number"]! };
        Stack<int> open = new Stack<int>(net);
        while(open.TryPop(out int id)) foreach(int other in wires[id]) if(net.Add(other)) open.Push(other);
        HashSet<(int, int)> counting = net.Select(id => byId[id]).Where(e => (int?)e["control_behavior"]?["circuit_contents_read_mode"] == 1).Select(e => TilesOf(e)[0]).ToHashSet();
        if(counting.Count != net.Count - 1 || !counting.SetEquals(Enumerable.Range(0, 8).Select(n => Step(onto, DirOf(at[onto]), n)))) return $"the gate at {onto} counts the wrong belts";
        gates.Add(((string)condition["first_signal"]!["name"]!, (int)condition["constant"]!, onto, DirOf(gate)));
    }
    HashSet<JsonObject> served = new HashSet<JsonObject>();
    int found = 0;
    while(gates.Count > 0) {
        // Rundherum, bis der Belt wieder am Anfang ankommt.
        HashSet<(int X, int Y)> ring = new HashSet<(int, int)>();
        (int X, int Y) t = gates[0].Onto;
        while(ring.Add(t)) {
            if(!at.TryGetValue(t, out JsonObject? e) || (string)e["name"]! == building) return $"ring is open at {t}";
            int dir = DirOf(e);
            t = Step(t, dir, (string?)e["type"] == "input" ? Enumerable.Range(1, 5).First(n => at.TryGetValue(Step(t, dir, n), out JsonObject? up) && (string?)up["type"] == "output" && DirOf(up) == dir) : 1);
        }
        if(t != gates[0].Onto) return $"ring closes at {t}";
        found++;
        List<(string Item, int Limit, (int X, int Y) Onto, int Side)> mine = gates.Where(g => ring.Contains(g.Onto)).ToList();
        gates.RemoveAll(mine.Contains);
        // Hoechstens zwei der mengenstaerksten Zutaten fahren auf einem Belt daneben.
        List<string> names = mine.Select(g => g.Item).ToList();
        if(names.Distinct().Count() != names.Count || names.Except(items).Any() || names.Count < items.Length - 2) return "gates " + string.Join(",", names);
        // Links und rechts aufgefahren heisst: je eine Spur. Keine darf je voll werden, dort passen 32 auf acht Belts.
        if(mine.Any(g => g.Limit < 1) || mine.GroupBy(g => g.Side).Any(lane => lane.Sum(g => g.Limit) > 26)) return "limits " + string.Join("+", mine.Select(g => g.Limit));
        foreach(JsonObject e in byId.Values.Where(e => ((string)e["name"]!).EndsWith("inserter"))) {
            if(ring.Contains(Step(TilesOf(e)[0], DirOf(e))) && at.TryGetValue(Step(TilesOf(e)[0], (DirOf(e) + 2) % 4), out JsonObject? m)) served.Add(m);
        }
    }
    if(found < rings) return $"{found} rings";
    return served.Count == EntitiesOf(bp, building).Count ? null : $"{served.Count} machines at the ring";
}
string[] parts9 = { "copper", "iron", "gear", "gravel", "coal", "tar", "steel", "stone", "sand" };
RecipeProto kit = BlockRecipe("kit", 30, new[] { Solid("wood", 1) }, parts9.Select((n, i) => Solid(n, 1 + i % 4)).ToArray());
StationBlockPlan ringed = blockPlanner.Plan(kit, null, new StationBlockOptions { Machines = 6 });
Check("ring: nine solid ingredients run in a circle past every machine", BlockFault(ringed, "plant") == null && CountOf(ringed, "plant") == 6 && RingFault(ringed, "plant", 1, parts9) == null);
StationBlockPlan ringedMost = PlanMost(kit, 1, 2);
Check("ring: a large block gets as many rings as its machines need", BlockFault(ringedMost, "plant") == null 
    && RingFault(ringedMost, "plant", 2, parts9) == null);
StationBlockPlan wideBlock = blockPlanner.Plan(simple, null, new StationBlockOptions { Machines = 30, CellsWide = 2, CellsHigh = 1 });
Check("dense: a fixed number is met exactly", BlockFault(wideBlock, "plant") == null && CountOf(wideBlock, "plant") == 30);

static List<string> NamesInOrder(StationBlockPlan p) => BlueprintOf(p)["entities"]!.AsArray().Select(e => (string)e!["name"]!).ToList();
Check("block: lamps stand next to poles and are built last", new[] { plainBlock, packed[(1, 1)] }.All(p => {
    List<string> names = NamesInOrder(p);
    int last = names.FindLastIndex(n => n != "small-lamp");
    List<(double X, double Y)> poles = EntitiesOf(BlueprintOf(p), "medium-electric-pole").Select(e => ((double)e["position"]!["x"]!, (double)e["position"]!["y"]!)).ToList();
    List<JsonObject> lamps = BlueprintOf(p)["entities"]!.AsArray().Skip(last + 1).Select(e => e!.AsObject()).ToList();
    return lamps.Count > 5 && lamps.All(l => poles.Any(q => Math.Max(Math.Abs(q.X - (double)l["position"]!["x"]!), Math.Abs(q.Y - (double)l["position"]!["y"]!)) <= 3));
}));

ProductionCatalog fuelCatalog = new ProductionCatalog {
    Crafters = blockCatalog.Crafters, Modules = blockCatalog.Modules, Fluids = blockCatalog.Fluids, Recipes = blockCatalog.Recipes, CanBuild = blockCatalog.CanBuild,
    Logistics = blockCatalog.Logistics.Values.Append(new LogisticProto { Name = "locomotive", Type = "locomotive", Slots = 3, Energy = new EnergyProto { Type = "burner", FuelCategories = new List<string> { "biomass" } } })
        .ToDictionary(p => p.Name),
    Items = new[] {
        new ItemProto { Name = "raw-fiber", StackSize = 100, FuelValue = 1, FuelCategories = new List<string> { "biomass" } },
        new ItemProto { Name = "coal", StackSize = 50, FuelValue = 1, FuelCategories = new List<string> { "chemical" } }
    }.ToDictionary(i => i.Name)
};
List<(string Name, int Count)> FuelIn(string? item, int count) {
    StationBlockPlan p = new StationBlockPlanner(bpGroups, bpStations, new HashSet<string>(), fuelCatalog)
        .Plan(simple, null, new StationBlockOptions { Fuel = new LocomotiveFuel(item, count) });
    JsonObject loco = EntitiesOf(BlueprintOf(p), "locomotive")[0];
    return (loco["items"]?.AsArray() ?? new JsonArray()).SelectMany(i => i!["items"]!["in_inventory"]!.AsArray()
        .Select((s, at) => ((string)i["id"]!["name"]!, (int)s!["stack"]! == at ? (int)s["count"]! : -1))).ToList();
}
string usualFuel = FuelIn(null, 50)[0].Name;
Check("trains: the chosen fuel is spread over the locomotive's slots", FuelIn("raw-fiber", 191).SequenceEqual(new[] { ("raw-fiber", 100), ("raw-fiber", 91) }));
Check("trains: no more fuel than fits, and none if none is wanted", FuelIn("raw-fiber", 9999).Sum(f => f.Count) == 300 && FuelIn("raw-fiber", 0).Count == 0);
Check("trains: a fuel the locomotive cannot burn is not used", FuelIn("coal", 50)[0].Name == usualFuel);

// Vor Ort hergestellte Zutaten: Wasser aus dem Nichts, Schlamm ueber zwei Schritte, Setzlinge aus dem Produkt selbst.
static CrafterProto Site(string name, params FluidBoxProto[] boxes) => Works(name, 3, "electric", boxes) with { Categories = new List<string> { name } };
static RecipeProto SiteRecipe(string building, double seconds, RecipeIo product, params RecipeIo[] ingredients) =>
    BlockRecipe("make-" + product.Name, seconds, new[] { product }, ingredients) with { Category = building, Categories = new List<string> { building } };
ProductionCatalog SiteCatalog(Func<string, bool> unlocked) => new ProductionCatalog {
    Crafters = blockCatalog.Crafters.Concat(new[] {
        Site("well", PipeBox("output", 0, -1, 0)), Site("digger", PipeBox("input", 0, -1, 0)), Site("washer", PipeBox("input", 0, -1, 0), PipeBox("output", 1, 0, 4)), Site("reactor")
    }).ToList(),
    Logistics = blockCatalog.Logistics, Modules = blockCatalog.Modules, Items = blockCatalog.Items, Fluids = blockCatalog.Fluids,
    Recipes = blockCatalog.Recipes.Values.Concat(new[] {
        SiteRecipe("well", 1, Liquid("water", 300)), SiteRecipe("digger", 1, Solid("soil", 2), Liquid("water", 50)),
        SiteRecipe("washer", 1, Liquid("sludge", 100), Solid("soil", 1), Liquid("water", 50)), SiteRecipe("reactor", 2, Solid("sprout", 2), Solid("sponge", 1))
    }).ToDictionary(r => r.Name),
    CanBuild = _ => true, Unlocked = unlocked, Suppliers = ware => ware == "sprout" ? 0 : 1
};
StationBlockPlan SitePlan(RecipeProto recipe, StationBlockOptions options, Func<string, bool>? unlocked = null) =>
    new StationBlockPlanner(bpGroups, bpStations, new HashSet<string>(), SiteCatalog(unlocked ?? (_ => true))).Plan(recipe, null, options);
static Dictionary<string, string> Making(params string[] wares) => wares.ToDictionary(w => w, _ => "make");
RecipeProto wet = BlockRecipe("wet", 2, new[] { Solid("gear", 1) }, Solid("steel", 1), Liquid("water", 100));
StationBlockPlan ownWater = SitePlan(wet, new StationBlockOptions { Machines = 6, Sources = Making("water") });
Check("on site: pumps in the block replace the water station", BlockFault(ownWater, "plant") == null && CountOf(ownWater, "well") == 2 && CountOf(ownWater, "train-stop") == 2
    && ownWater.Production!.Flows.First(f => f.Item == "water") is { Source: "make", Stations: 0 } && ownWater.Production.Site.Single() is { Building: "well", Count: 2 });
Check("on site: without a choice the train brings it, and all choices are listed", SitePlan(wet, new StationBlockOptions { Machines = 6 }).Production!.Flows.First(f => f.Item == "water") is { Source: "station" } offered
    && offered.Sources.SequenceEqual(new[] { "station", "make", "open" }));
Check("on site: what no train delivers yet is made in the block by default", SitePlan(BlockRecipe("grow-sponge", 4, new[] { Solid("sponge", 1) }, Solid("sprout", 1), Liquid("water", 20)),
    new StationBlockOptions { Machines = 4 }).Production!.Flows.Where(f => f.Source != null).Select(f => f.Source).SequenceEqual(new[] { "make", "station" }));
Check("on site: a recipe that is not researched yet is not offered", !SitePlan(wet, new StationBlockOptions { Machines = 6, Sources = Making("water") }, _ => false)
    .Production!.Flows.First(f => f.Item == "water").Sources.Contains("make"));
StationBlockOptions WithMemory(string ware, WareChoice choice, Dictionary<string, string>? sources = null) => new StationBlockOptions {
    Machines = 6, Sources = sources ?? new Dictionary<string, string>(), Remembered = new Dictionary<string, WareChoice> { [ware] = choice }
};
string? SourceOf(RecipeProto recipe, StationBlockOptions options, Func<string, bool>? unlocked = null) => SitePlan(recipe, options, unlocked).Production!.Flows.First(f => f.Item == "water").Source;
Check("remembered: water made in the block once is made there again, until something else is chosen",
    SitePlan(wet, WithMemory("request:water", new WareChoice(Source: "make"))).Blueprint == ownWater.Blueprint
    && SourceOf(wet, WithMemory("request:water", new WareChoice(Source: "make"), new Dictionary<string, string> { ["water"] = "station" })) == "station"
    && SourceOf(wet, WithMemory("request:water", new WareChoice(Source: "open"))) == "open");
Check("remembered: what does not work in this block falls back to the train", SourceOf(wet, WithMemory("request:water", new WareChoice(Source: "make")), _ => false) == "station");
Check("remembered: leaving out a station only counts for blocks without machines", SourceOf(wet, WithMemory("request:water", new WareChoice(Include: false))) == "station");
RecipeProto sponge = BlockRecipe("grow-sponge", 4, new[] { Solid("sponge", 1) }, Solid("sprout", 1), Liquid("sludge", 20));
StationBlockPlan ownSprouts = SitePlan(sponge, new StationBlockOptions { Machines = 24, Sources = Making("sprout", "sludge") });
Check("on site: a chain of several steps and a feedback loop fit in", BlockFault(ownSprouts, "plant") == null && CountOf(ownSprouts, "plant") == 24 && CountOf(ownSprouts, "train-stop") == 1
    && ownSprouts.Production!.Site.Select(s => s.Building).Order().SequenceEqual(new[] { "digger", "reactor", "washer", "well" })
    && ownSprouts.Production.Site.All(s => CountOf(ownSprouts, s.Building) == s.Count));
Check("on site: what goes back into the loop is not delivered", Math.Abs(ownSprouts.Production!.Flows.First(f => f.Item == "sponge").PerMin - 24 * 15 / 2.0) < 1e-6);
Check("on site: the loop starts from a stock ordered for its machines", ownSprouts.Production.Starter is { Item: "sponge", Building: "reactor" } stock
    && EntitiesOf(BlueprintOf(ownSprouts), "reactor") is var reactors && reactors.Count == stock.Buildings && stock.Each * stock.Buildings * 2 >= 24
    && reactors.All(r => (int)r["items"]![0]!["items"]!["in_inventory"]![0]!["count"]! == stock.Each && (string)r["items"]![0]!["id"]!["name"]! == "sponge"));
// Zwei Maschinen brauchen mehr Erde, als ein Belt traegt.
StationBlockPlan ownSoil = SitePlan(BlockRecipe("wash", 1, new[] { Solid("gear", 1) }, Solid("soil", 5)), new StationBlockOptions { Machines = 4, CellsHigh = 2, Sources = Making("soil", "water") });
Check("on site: more than one belt can carry comes from several plants", BlockFault(ownSoil, "plant") == null && CountOf(ownSoil, "plant") == 4 && CountOf(ownSoil, "train-stop") == 1
    && ownSoil.Production!.Site.First(s => s.Item == "soil").Count is >= 11 && ownSoil.Production.Site.All(s => CountOf(ownSoil, s.Building) == s.Count));
// Eine einzige Schlange vom ersten bis zum letzten Verbraucher: An einem Splitter bekaeme sonst ein Ast lange nichts von den knappen Setzlingen.
static int OnOneBelt(JsonObject bp, string from, string to) {
    Dictionary<(int X, int Y), JsonObject> at = new Dictionary<(int, int), JsonObject>();
    foreach(JsonObject e in bp["entities"]!.AsArray().Select(e => e!.AsObject()).Where(e => (string)e["name"]! == from || (string)e["name"]! == to
        || (string)e["name"]! is "transport-belt" or "underground-belt" || ((string)e["name"]!).EndsWith("inserter"))) foreach((int, int) t in TilesOf(e)) at.TryAdd(t, e);
    string NameAt((int, int) t) => at.TryGetValue(t, out JsonObject? e) ? (string)e["name"]! : "";
    (int X, int Y) Step((int X, int Y) t, int dir, int n = 1) => (t.X + n * new[] { 0, 1, 0, -1 }[dir], t.Y + n * new[] { -1, 0, 1, 0 }[dir]);
    List<((int X, int Y) Grab, (int X, int Y) Drop)> hands = EntitiesOf(bp, "inserter").Concat(EntitiesOf(bp, "fast-inserter")).Concat(EntitiesOf(bp, "long-handed-inserter")).Select(e => {
        int dir = (int)(e["direction"] ?? 0)! / 4, reach = (string)e["name"]! == "long-handed-inserter" ? 2 : 1;
        return (Step(TilesOf(e)[0], dir, reach), Step(TilesOf(e)[0], (dir + 2) % 4, reach));
    }).ToList();
    return hands.Where(h => NameAt(h.Grab) == from).Max(start => {
        HashSet<(int, int)> path = new HashSet<(int, int)>();
        for((int X, int Y) t = start.Drop; NameAt(t) is "transport-belt" or "underground-belt" && path.Add(t); ) {
            int dir = (int)(at[t]["direction"] ?? 0)! / 4;
            t = (string?)at[t]["type"] == "input" ? Step(t, dir, Enumerable.Range(1, 5).First(n => (string?)(at.GetValueOrDefault(Step(t, dir, n)) ?? new JsonObject())["type"] == "output")) : Step(t, dir);
        }
        return hands.Where(h => path.Contains(h.Grab) && NameAt(h.Drop) == to).Select(h => at[h.Drop]).Distinct().Count();
    });
}
Check("on site: scarce seedlings travel on one belt past every machine", OnOneBelt(BlueprintOf(ownSprouts), "reactor", "plant") == 24);

// Zwei Ausgaenge nebeneinander verbindet das Spiel nicht; nur ein Durchgang reicht ein Fluid von Maschine zu Maschine weiter.
StationBlockPlan Ducted(string flow) => new StationBlockPlanner(bpGroups, bpStations, new HashSet<string>(), new ProductionCatalog {
    Crafters = new List<CrafterProto> { Works("plant", 5, "electric", new FluidBoxProto { Kind = "output", Connections = new List<FluidConnectionProto> {
        new FluidConnectionProto { X = -2, Y = 0, Direction = 12, Flow = flow }, new FluidConnectionProto { X = 2, Y = 0, Direction = 4, Flow = flow } } }) },
    Logistics = blockCatalog.Logistics, Modules = blockCatalog.Modules, Items = blockCatalog.Items, Fluids = blockCatalog.Fluids, Recipes = blockCatalog.Recipes, CanBuild = _ => true
}).Plan(BlockRecipe("ducted", 2, new[] { Liquid("steam", 10) }, Solid("steel", 1)), null, new StationBlockOptions { Machines = 12, CellsWide = 2 });
int PipedMachines(StationBlockPlan p) {
    HashSet<(int, int)> pipes = EntitiesOf(BlueprintOf(p), "pipe").Concat(EntitiesOf(BlueprintOf(p), "pipe-to-ground")).Select(e => TilesOf(e)[0]).ToHashSet();
    return EntitiesOf(BlueprintOf(p), "plant").Count(e => {
        (int x, int y) = ((int)Math.Floor((double)e["position"]!["x"]!), (int)Math.Floor((double)e["position"]!["y"]!));
        bool upright = (int)(e["direction"] ?? 0)! % 8 == 0;
        return upright ? pipes.Contains((x - 3, y)) || pipes.Contains((x + 3, y)) : pipes.Contains((x, y - 3)) || pipes.Contains((x, y + 3));
    });
}
Check("dense: fluids pass from machine to machine only through real passages",
    Ducted("output").Production!.Ok && PipedMachines(Ducted("output")) == 12 && Ducted("input-output").Production!.Ok && PipedMachines(Ducted("input-output")) < 12);

// Teilausbau: gleicher Block, weniger Maschinen. Der ganze muss spaeter Teil fuer Teil genau darueber passen.
static HashSet<string> PartsOf(string blueprint) => BlueprintCodec.Decode(blueprint)["blueprint"]!["entities"]!.AsArray()
    .Select(e => { JsonObject o = e!.DeepClone().AsObject(); o.Remove("entity_number"); return o.ToJsonString(); }).ToHashSet();
static bool IsMachinery(string part, string building) => part.Contains($"\"{building}\"") || part.Contains("inserter\"");
static string? StarterFault(StationBlockPlan plan, string building, int machines, params string[] own) {
    if(plan.Starter?.Blueprint == null || plan.Expansion == null) return "no starter";
    StationBlockPlan starter = plan.Starter;
    if(CountOf(starter, building) != machines || starter.Production!.Machines != machines) return $"{CountOf(starter, building)} machines";
    HashSet<string> all = PartsOf(plan.Blueprint!), few = PartsOf(starter.Blueprint!), late = PartsOf(plan.Expansion);
    if(!few.IsSubsetOf(all)) return "moved parts";
    if(all.Except(few).FirstOrDefault(p => !IsMachinery(p, building) && !own.Any(o => IsMachinery(p, o))) is string lost) return "lost " + lost;
    if(late.Any(p => p.Contains("locomotive") || p.Contains("-wagon")) || !late.SetEquals(all.Where(p => !p.Contains("locomotive\"") && !p.Contains("-wagon\"")))) return "expansion";
    if(starter.Trains != plan.Trains || PowerNetworks(BlueprintOf(starter)) != 1) return "trains or power";
    // Jeder Inserter, der sonst an einer Maschine stand, steht auch jetzt an einer; sonst wirft er die Ware auf den Boden.
    HashSet<(int, int)> Ground(StationBlockPlan p) => new[] { building }.Concat(own).SelectMany(b => EntitiesOf(BlueprintOf(p), b)).SelectMany(TilesOf).ToHashSet();
    HashSet<(int, int)> before = Ground(plan), now = Ground(starter);
    foreach(JsonObject e in BlueprintOf(starter)["entities"]!.AsArray().Select(e => e!.AsObject()).Where(e => ((string)e["name"]!).EndsWith("inserter"))) {
        (int x, int y) = TilesOf(e)[0];
        int dir = (int)(e["direction"] ?? 0)! / 4, dx = new[] { 0, 1, 0, -1 }[dir], dy = new[] { -1, 0, 1, 0 }[dir];
        foreach((int, int) t in new[] { (x + dx, y + dy), (x - dx, y - dy) }) if(before.Contains(t) && !now.Contains(t)) return $"idle inserter at {x},{y}";
    }
    // Kabel zeigen auf dieselben Teile wie vorher.
    List<string> Wires(StationBlockPlan p) {
        Dictionary<int, string> at = BlueprintOf(p)["entities"]!.AsArray().ToDictionary(e => (int)e!["entity_number"]!, e => $"{e!["name"]}{e["position"]!.ToJsonString()}");
        return BlueprintOf(p)["wires"]!.AsArray().Select(w => $"{at[(int)w![0]!]}/{w[1]}/{at[(int)w[2]!]}/{w[3]}").ToList();
    }
    return Wires(starter).Except(Wires(plan)).Any() || Wires(plan).Count != Wires(starter).Count ? "wires" : null;
}
StationBlockPlan staged = packed[(1, 1)].WithStarter(4);
Check("starter: a few machines now, everything else already in place", StarterFault(staged, "plant", 4) == null && staged.Blueprint == packed[(1, 1)].Blueprint
    && StarterFault(plainBlock.WithStarter(2), "plant", 2) == null && StarterFault(ringed.WithStarter(3), "plant", 3) == null);
Check("starter: amounts belong to the machines that stand there", Math.Abs(staged.Starter!.Production!.Flows.First(f => f.Item == "steel").PerMin - 24) < 1e-6
    && Math.Abs(staged.Starter.Production.PowerW * staged.Production!.Machines - staged.Production.PowerW * 4) < 1e-3);
Check("starter: none if all machines are wanted anyway", plainBlock.WithStarter(6).Starter == null && plainBlock.WithStarter(0).Expansion == null
    && blockPlanner.Plan(simple, null, new StationBlockOptions { Machines = 6, Initial = 2 }).Starter?.Production?.Machines == 2);
Check("starter: machines for own ingredients shrink with it", StarterFault(ownSprouts.WithStarter(4), "plant", 4, "digger", "reactor", "washer", "well") is null
    && ownSprouts.WithStarter(4).Starter is StationBlockPlan fewSprouts && fewSprouts.Production!.Site.All(s => CountOf(fewSprouts, s.Building) == s.Count)
    && fewSprouts.Production.Site.Sum(s => s.Count) < ownSprouts.Production!.Site.Sum(s => s.Count)
    && StarterFault(ownWater.WithStarter(1), "plant", 1, "well") == null && CountOf(ownWater.WithStarter(1).Starter!, "well") == 1);
Check("starter: rows fed by different plants keep them all", StarterFault(ownSoil.WithStarter(1), "plant", 1, "well", "digger") == null
    && CountOf(ownSoil.WithStarter(1).Starter!, "digger") == CountOf(ownSoil, "digger"));
// Laeuft ein Fluid durch die Maschinen, muss jede gesetzte ueber gesetzte Nachbarn an ein Rohr kommen.
static int CutOff(StationBlockPlan p) {
    HashSet<(int, int)> pipes = EntitiesOf(BlueprintOf(p), "pipe").Concat(EntitiesOf(BlueprintOf(p), "pipe-to-ground")).Select(e => TilesOf(e)[0]).ToHashSet();
    List<(int X, int Y)> open = EntitiesOf(BlueprintOf(p), "plant").Select(e => ((int)Math.Floor((double)e["position"]!["x"]!), (int)Math.Floor((double)e["position"]!["y"]!))).ToList();
    HashSet<(int X, int Y)> reached = open.Where(m => pipes.Contains((m.X - 3, m.Y)) || pipes.Contains((m.X + 3, m.Y))).ToHashSet();
    while(open.FirstOrDefault(m => !reached.Contains(m) && (reached.Contains((m.X - 5, m.Y)) || reached.Contains((m.X + 5, m.Y)))) is (int, int) next && next != default) reached.Add(next);
    return open.Count - reached.Count;
}
Check("starter: no gap where fluids pass from machine to machine", Enumerable.Range(1, 11).All(n => Ducted("input-output").WithStarter(n) is StationBlockPlan d
    && StarterFault(d, "plant", n) == null && CutOff(d.Starter!) == 0));
BlockTestReport startedSmall = BlockTestReport.Read(plainBlock.WithStarter(2).Starter!, JsonDocument.Parse("""{"phase":"done","minutes":4}""").RootElement);
Check("starter: it can be tested on its own", startedSmall.Machines == 0 && new BlockTestJob(plainBlock.WithStarter(2).Starter!, null).MeasureMinutes > 0);

// Nur Stationen, aber genug fuer die Maschinen, die der Benutzer selbst daneben baut.
StationBlockPlan bare = blockPlanner.Plan(simple, null, new StationBlockOptions { StationsOnly = true, Machines = 30 });
Check("stations only: as many stops as that many machines need", bare is { Error: null, Production: null } && CountOf(bare, "plant") == 0 && StationOf(bare, "request:steel") is { Stops: 3, PerMin: 1800 }
    && StationOf(bare, "request:coal").Stops == 2 && EntitiesOf(BlueprintOf(bare), "train-stop").Count == bare.Stations.Where(s => s.Included).Sum(s => s.Stops)
    && bare.Trains == EntitiesOf(BlueprintOf(bare), "locomotive").Count && PowerNetworks(BlueprintOf(bare)) == 1);
Check("stations only: fuel and ash get stations too", blockPlanner.Plan(simple with { Ingredients = new List<RecipeIo> { Solid("steel", 1) } }, null, new StationBlockOptions { StationsOnly = true, Machines = 4, Building = "stove" }) is StationBlockPlan bareStove
    && StationOf(bareStove, "deliver:ash").Included && bareStove.Stations.Select(s => s.Role).SequenceEqual(bareStove.Stations.Select(s => s.Role).OrderBy(r => r)));
Check("stations only: too many machines need too many stops", blockPlanner.Plan(simple, null, new StationBlockOptions { StationsOnly = true, Machines = 500 }) is { Error: "too_many_stations", MaxStations: > 5 });

RecipeProto dirty = BlockRecipe("dirty", 2, new[] { Solid("gear", 2), Solid("gravel", 1), Liquid("gas", 100) }, Solid("steel", 2));
StationBlockPlan ByMode(string mode) => blockPlanner.Plan(dirty, "gear", new StationBlockOptions {
    Machines = 4, Byproducts = new Dictionary<string, string> { ["gravel"] = mode, ["gas"] = mode }
});
StationBlockPlan byTrain = ByMode("block"), byOverflow = ByMode("overflow"), byDrain = ByMode("drain");
Check("byproducts: by default a train takes them", blockPlanner.Plan(dirty, "gear", new StationBlockOptions { Machines = 4 }).Blueprint == byTrain.Blueprint
    && BlockFault(byTrain, "plant") == null && CountOf(byTrain, "train-stop") == 4 && CountOf(byTrain, "py-burner") == 0 && CountOf(byTrain, "py-gas-vent") == 0);
Check("byproducts: overflow keeps the station and burns the rest", BlockFault(byOverflow, "plant") == null && CountOf(byOverflow, "train-stop") == 4
    && CountOf(byOverflow, "py-burner") == 2 && CountOf(byOverflow, "py-gas-vent") == 1 && CountOf(byOverflow, "py-overflow-valve") == 1
    && EntitiesOf(BlueprintOf(byOverflow), "splitter").Any(e => (string?)e["output_priority"] == "right" && (double)e["position"]!["x"]! > 99));
Check("byproducts: a full drain needs no station", BlockFault(byDrain, "plant") == null && CountOf(byDrain, "train-stop") == 2
    && CountOf(byDrain, "py-burner") == 2 && CountOf(byDrain, "py-gas-vent") == 1 && CountOf(byDrain, "py-overflow-valve") == 0
    && StationOf(byDrain, "deliver:gravel") is { Included: false });
Check("remembered: a byproduct is handled like the last time", blockPlanner.Plan(dirty, "gear", new StationBlockOptions {
    Machines = 4, Remembered = new Dictionary<string, WareChoice> { ["deliver:gravel"] = new WareChoice(Byproduct: "drain"), ["deliver:gas"] = new WareChoice(Byproduct: "drain") }
}).Blueprint == byDrain.Blueprint);
Check("block: delivering stations keep their lamp when machines are added", ReadyLamps(byTrain, 3) && ReadyLamps(plainBlock, 1));
Check("byproducts: only what the game can destroy may be drained", byTrain.Production!.Flows.First(f => f.Item == "gravel").Modes.Count == 3
    && blockPlanner.Plan(BlockRecipe("odd", 2, new[] { Solid("gear", 1), Solid("barrel", 1) }, Solid("steel", 1)), "gear", new StationBlockOptions {
        Machines = 2, Byproducts = new Dictionary<string, string> { ["barrel"] = "drain" }
    }).Production!.Flows.First(f => f.Item == "barrel") is { Mode: "block", Modes.Count: 1 });

StationBlockPlan burning = blockPlanner.Plan(simple with { Ingredients = new List<RecipeIo> { Solid("steel", 1) } }, null, new StationBlockOptions { Machines = 4, Building = "stove" });
Check("block: burner machines get fuel by train and burn their own ash", BlockFault(burning, "stove") == null
    && burning.Production!.Flows.First(f => f.Item == "coal") is { Fuel: true, Stations: 1 }
    && burning.Production.Flows.First(f => f.Item == "ash") is { Fuel: true, Mode: "drain", Stations: 0 } && CountOf(burning, "py-burner") == 2);
CrafterProto farm = Works("farm", 5, "electric") with { Speed = 0.5, ModuleSlots = 4, BaseSpeed = -100, ModuleCategories = new List<string> { "moss" }, Categories = new List<string> { "farming" } };
BuildingChoice FarmWith(params string[] modules) => FarmFor(BlockRecipe("grow", 1, new[] { Solid("moss", 1) }), modules);
BuildingChoice FarmFor(RecipeProto recipe, params string[] modules) => new ProductionCatalog {
    Crafters = new List<CrafterProto> { farm }, Logistics = blockCatalog.Logistics, Items = blockCatalog.Items, Fluids = blockCatalog.Fluids, Recipes = blockCatalog.Recipes, CanBuild = _ => true,
    Modules = modules.ToDictionary(m => m, m => new ModuleProto { Name = m, Category = "moss", Effects = new Dictionary<string, double> { ["speed"] = 100 } })
}.BuildingsFor(recipe with { Category = "farming", Categories = new List<string> { "farming" } })[0];
Check("block: a farm's built-in speed penalty counts against its modules", FarmWith("moss-mk01") is { Buildable: true, Speed: 2 } && FarmWith() is { Buildable: false, Speed: < 0.01 });
Check("block: a recipe can refuse modules the building would take", FarmFor(BlockRecipe("grow", 1, new[] { Solid("moss", 1) }) with { ModuleCategories = new List<string> { "tree" } }, "moss-mk01").Module == null);
Check("block: a variant the game swaps in by itself is never offered", new ProductionCatalog {
    Crafters = blockCatalog.Crafters.Append(Works("plant-turd", 5, "electric") with { Item = "plant", Speed = 0.3 }).ToList(), Logistics = blockCatalog.Logistics,
    Modules = blockCatalog.Modules, Items = blockCatalog.Items, Fluids = blockCatalog.Fluids, Recipes = blockCatalog.Recipes, CanBuild = _ => true
}.BuildingsFor(BlockRecipe("x", 1, new[] { Solid("gear", 1) }, Solid("steel", 1))).Select(b => b.Name).Order().SequenceEqual(new[] { "plant", "stove" }));
StationBlockPlan rushed = blockPlanner.Plan(BlockRecipe("rush", 1, new[] { Solid("gear", 20) }, Solid("steel", 20)), null, new StationBlockOptions { Machines = 1 });
Check("block: too few inserters lower the load instead of failing", rushed.Production is { Ok: true, Load: < 1 } && BlockFault(rushed, "plant") == null);
StationBlockPlan rushedStove = blockPlanner.Plan(BlockRecipe("rush", 1, new[] { Solid("gear", 10) }, Solid("steel", 10)), null, new StationBlockOptions { Machines = 1, Building = "stove" });
Check("block: a throttled burner machine also burns less", rushedStove.Production is { Ok: true, Load: < 1 }
    && Math.Abs(rushedStove.Production.Flows.First(f => f.Item == "coal").PerMin - 100_000.0 / 4_000_000 * 60 * rushedStove.Production.Load) < 1e-9);
Check("block: a size that fits is found from far above", tooMany.Production!.Fits is int fitting
    && blockPlanner.Plan(simple, null, new StationBlockOptions { Machines = fitting }).Production!.Ok);
StationBlockPlan flooded = blockPlanner.Plan(BlockRecipe("flood", 1, new[] { Solid("gear", 1) }, Liquid("steam", 500)), null, new StationBlockOptions { Machines = 9 });
Check("block: more fluid than a station can pump is refused", flooded.Production is { Ok: false, Failure: "fluid_limit", FailureItem: "steam", Fits: 2 });
Check("block: an item the recipe does not make falls back to its product",
    blockPlanner.Plan(simple, "nonsense", new StationBlockOptions { Machines = 2 }) is { Label: "gear", Production.Ok: true });
bool stopped = false;
try { blockPlanner.Plan(simple, null, new StationBlockOptions { Machines = 6 }, new CancellationToken(true)); } catch(OperationCanceledException) { stopped = true; }
Check("block: a cancelled request stops calculating", stopped);

// Eine Kette vom Rohstoff bis zum Ziel: Der Ausschuss laeuft zurueck, eine Stufe braucht ein Fluid.
static RecipeProto Mill(string name, RecipeIo[] products, params RecipeIo[] ingredients) => BlockRecipe(name, 5, products, ingredients) with {
    Category = "milling", Categories = new List<string> { "milling" }
};
ProductionCatalog ChainCatalog(Func<string, bool> unlocked, RecipeIo? polishWith = null) => new ProductionCatalog {
    Crafters = blockCatalog.Crafters.Select(c => c.Name == "plant" ? c with { Categories = new List<string> { "milling" } } : c).ToList(),
    Logistics = blockCatalog.Logistics, Modules = blockCatalog.Modules, Items = blockCatalog.Items, Fluids = blockCatalog.Fluids, CanBuild = _ => true,
    Unlocked = unlocked, Raws = new List<string> { "rock", "sludge" },
    Recipes = new[] {
        Mill("crush", new[] { Solid("coarse", 5), Solid("gravel", 2) }, Solid("rock", 10)),
        Mill("sieve", new[] { Solid("fine", 1), Solid("rejects", 1) }, Solid("coarse", 2)),
        Mill("recrush", new[] { Solid("fine", 0.5) }, Solid("rejects", 1)),
        Mill("polish", new[] { Solid("gem", 1), Solid("dust", 1) }, Solid("fine", 2), polishWith ?? Liquid("oil", 10)),
        Mill("shortcut", new[] { Solid("gem", 5) }, Solid("coarse", 1)),
        Void("gravel", "py-incineration", false), Void("dust", "py-incineration", false)
    }.ToDictionary(r => r.Name)
};
ProductionCatalog chainCatalog = ChainCatalog(r => r != "shortcut");
ChainPlan chainPlan = new ChainSolver(chainCatalog).Solve("rock", "gem", 6)!;
Check("chain: rejects are worked up again and count towards the target", Math.Abs(chainPlan.TargetPerSecond - 6 * 0.1875) < 1e-6
    && chainPlan.Steps.Select(s => s.Recipe.Name).ToHashSet().SetEquals(new[] { "crush", "sieve", "recrush", "polish" }));
Check("chain: what leaves the block is told apart from what stays on the ring",
    chainPlan.Outputs.Select(o => o.Name).SequenceEqual(new[] { "gem", "gravel", "dust" }) && chainPlan.Inner.All(w => w.Inner) && chainPlan.Inputs.Select(i => i.Name).SequenceEqual(new[] { "rock", "oil" }));
Check("chain: a better recipe is only used once it is researched",
    new ChainSolver(ChainCatalog(_ => true)).Solve("rock", "gem", 6)!.Steps.Select(s => s.Recipe.Name).SequenceEqual(new[] { "crush", "shortcut" }));
Check("chain: no way to the target means no plan", new ChainSolver(ChainCatalog(r => r != "shortcut" && r != "sieve")).Solve("rock", "gem", 6) == null);
Check("chain: only raws that lead to the target are offered", new ChainSolver(chainCatalog).RawsFor("gem").SequenceEqual(new[] { "rock" }));
Check("chain: a single recipe is no chain", new ChainSolver(chainCatalog).RawsFor("coarse").Count == 0);

StationBlockPlanner chainPlanner = new StationBlockPlanner(TrainGroupIndex.Empty, new Dictionary<string, int> { [Unload("[item=gravel]")] = 1 }, new HashSet<string>(), chainCatalog);
RecipeProto polish = chainCatalog.Recipes["polish"];
static int GatesOf(StationBlockPlan p, string signal) => EntitiesOf(BlueprintOf(p), "transport-belt")
    .Count(e => (string?)e["control_behavior"]?["circuit_condition"]?["first_signal"]?["name"] == signal);
StationBlockPlan chainBlock = chainPlanner.Plan(polish, "gem", new StationBlockOptions { ChainFrom = "rock", ChainPerMin = 60 });
string? chainFault = BlockFault(chainBlock, "plant");
if(chainFault != null) Console.WriteLine("   " + chainFault);
Check("chain: one ring carries every step and all of it is connected", chainFault == null && chainBlock.Production is { Ok: true, Rings: 1 }
    && CountOf(chainBlock, "plant") == chainBlock.Production.Machines && chainBlock.Production.Flows.First(f => f.Item == "gem").PerMin >= 59.99);
Check("chain: the raw passes a clocked gate that counts the whole ring", GatesOf(chainBlock, "rock") == 1 && GatesOf(chainBlock, "signal-T") == 1 && GatesOf(chainBlock, "signal-C") == 1
    && EntitiesOf(BlueprintOf(chainBlock), "transport-belt").Count(e => (int?)e["control_behavior"]?["circuit_contents_read_mode"] == 2) == 1);
Check("chain: a splitter takes each finished ware off the ring", EntitiesOf(BlueprintOf(chainBlock), "splitter").Select(e => (string?)e["filter"]?["name"]).Where(n => n != null)
    .ToHashSet().SetEquals(new[] { "gem", "gravel", "dust" }));
Check("chain: every machine is listed with its size", chainBlock.Production!.Site.Count == 4 && chainBlock.Production.Site.All(m => m is { Width: 5, Height: 5 })
    && chainBlock.Production.Site.Sum(m => m.Count) == chainBlock.Production.Machines);
Check("chain: a byproduct with buyers goes on the train and never blocks, the rest is burnt",
    chainBlock.Production!.Flows.First(f => f.Item == "gravel") is { Mode: "overflow", Stations: 1 } && chainBlock.Production.Flows.First(f => f.Item == "dust") is { Mode: "drain", Stations: 0 });
// Mit Kalk als zweiter Zutat von aussen: Sie faehrt spaeter auf und hat ihr eigenes Tor.
ProductionCatalog limeCatalog = ChainCatalog(r => r != "shortcut", Solid("lime", 1));
StationBlockPlan limeBlock = new StationBlockPlanner(TrainGroupIndex.Empty, new Dictionary<string, int>(), new HashSet<string>(), limeCatalog)
    .Plan(limeCatalog.Recipes["polish"], "gem", new StationBlockOptions { ChainFrom = "rock", ChainPerMin = 60 });
chainFault = BlockFault(limeBlock, "plant");
if(chainFault != null) Console.WriteLine("   " + chainFault);
Check("chain: a second ingredient from outside has a clocked gate of its own", chainFault == null && GatesOf(limeBlock, "lime") == 1 && GatesOf(limeBlock, "signal-C") == 2);
// Ein Belt zaehlt nur bis zum naechsten Splitter: vor und hinter der Auffahrt muss je einer melden, dazu der am Anfang.
Check("chain: every stretch of the return way is counted", EntitiesOf(BlueprintOf(limeBlock), "transport-belt").Count(e => (int?)e["control_behavior"]?["circuit_contents_read_mode"] == 2) == 3);
StationBlockPlan chainMost = chainPlanner.Plan(polish, "gem", new StationBlockOptions { ChainFrom = "rock", Most = true });
chainFault = BlockFault(chainMost, "plant");
if(chainFault != null) Console.WriteLine("   " + chainFault);
Check("chain: a large block splits into lines with a gate each", chainFault == null && chainMost.Production is { Rings: > 1 } && GatesOf(chainMost, "rock") == chainMost.Production.Rings);
Dictionary<(int, int), StationBlockPlan> chainSizes = new[] { (1, 2), (2, 1), (2, 2) }.ToDictionary(s => s,
    s => chainPlanner.Plan(polish, "gem", new StationBlockOptions { ChainFrom = "rock", Most = true, CellsWide = s.Item1, CellsHigh = s.Item2 }));
foreach(((int, int) cells, StationBlockPlan p) in chainSizes) if(BlockFault(p, "plant") is string fault) Console.WriteLine($"   {cells}: {fault}");
Check("chain: every block size works and never makes less than a single cell", chainSizes.All(p => BlockFault(p.Value, "plant") == null
    && (p.Value.Production!.CellsWide, p.Value.Production.CellsHigh) == p.Key
    && p.Value.Production.Flows.First(f => f.Item == "gem").PerMin >= chainMost.Production!.Flows.First(f => f.Item == "gem").PerMin - 1e-6));
// So viele getrennte Rohrnetze liegen an den Maschinen an.
static int PipeNetsAt(StationBlockPlan p, string building) {
    JsonObject bp = BlueprintOf(p);
    Dictionary<(int X, int Y), int?> pipes = EntitiesOf(bp, "pipe").ToDictionary(e => TilesOf(e)[0], _ => (int?)null);
    foreach(JsonObject e in EntitiesOf(bp, "pipe-to-ground")) pipes[TilesOf(e)[0]] = (int)(e["direction"] ?? 0)! / 4;
    (int X, int Y) Step((int X, int Y) t, int dir, int n = 1) => (t.X + n * new[] { 0, 1, 0, -1 }[dir], t.Y + n * new[] { -1, 0, 1, 0 }[dir]);
    HashSet<(int X, int Y)> beside = EntitiesOf(bp, building).SelectMany(TilesOf).SelectMany(t => Enumerable.Range(0, 4).Select(d => Step(t, d))).Where(pipes.ContainsKey).ToHashSet();
    HashSet<(int X, int Y)> seen = new HashSet<(int, int)>();
    int nets = 0;
    foreach((int, int) start in beside) {
        if(seen.Contains(start)) continue;
        nets++;
        Stack<(int X, int Y)> open = new Stack<(int, int)>(new[] { start });
        while(open.TryPop(out (int X, int Y) t)) {
            if(!seen.Add(t)) continue;
            int? own = pipes[t];
            // Ein Tunnel ist nur nach vorne offen, hinten geht es unter der Erde weiter.
            foreach(int d in own == null ? new[] { 0, 1, 2, 3 } : new[] { own.Value }) {
                if(pipes.TryGetValue(Step(t, d), out int? other) && (other == null || other == (d + 2) % 4)) open.Push(Step(t, d));
            }
            if(own == null) continue;
            int back = (own.Value + 2) % 4, far = Enumerable.Range(1, 10).FirstOrDefault(n => pipes.TryGetValue(Step(t, back, n), out int? other) && other == back);
            if(far > 0) open.Push(Step(t, back, far));
        }
    }
    return nets;
}
// Das Oel faellt im Block an, reicht aber nicht: Was mit dem Zug kommt, muss bei jeder Linie ankommen und nicht nur bei der ersten.
Dictionary<string, RecipeProto> oilyRecipes = new Dictionary<string, RecipeProto>(chainCatalog.Recipes) {
    ["sieve"] = Mill("sieve", new[] { Solid("fine", 1), Solid("rejects", 1), Liquid("oil", 2) }, Solid("coarse", 2))
};
ProductionCatalog oilyCatalog = new ProductionCatalog {
    Crafters = chainCatalog.Crafters, Logistics = chainCatalog.Logistics, Modules = chainCatalog.Modules, Items = chainCatalog.Items, Fluids = chainCatalog.Fluids,
    Recipes = oilyRecipes, Raws = chainCatalog.Raws, CanBuild = _ => true, Unlocked = r => r != "shortcut"
};
StationBlockPlan oily = new StationBlockPlanner(TrainGroupIndex.Empty, new Dictionary<string, int>(), new HashSet<string>(), oilyCatalog)
    .Plan(oilyCatalog.Recipes["polish"], "gem", new StationBlockOptions { ChainFrom = "rock", Most = true, CellsHigh = 2 });
chainFault = BlockFault(oily, "plant");
if(chainFault != null) Console.WriteLine("   " + chainFault);
Check("chain: a fluid that is made inside and also delivered reaches every line", chainFault == null && oily.Production is { Rings: > 1 } && PipeNetsAt(oily, "plant") == 1
    && oily.Production.Site.Count(m => m.Recipe == "polish") == 2 && StationOf(oily, "request:oil").Included);
// Langsame Maschinen: In einer Zelle geht der Platz aus, bevor die Station am Ende ist.
ProductionCatalog slowCatalog = new ProductionCatalog {
    Crafters = chainCatalog.Crafters.Select(c => c.Name == "plant" ? c with { Speed = c.Speed / 3 } : c).ToList(), Logistics = chainCatalog.Logistics, Modules = chainCatalog.Modules,
    Items = chainCatalog.Items, Fluids = chainCatalog.Fluids, Recipes = chainCatalog.Recipes, Raws = chainCatalog.Raws, CanBuild = _ => true, Unlocked = r => r != "shortcut"
};
StationBlockPlan SlowChain(int wide, int high) => new StationBlockPlanner(TrainGroupIndex.Empty, new Dictionary<string, int>(), new HashSet<string>(), slowCatalog)
    .Plan(polish, "gem", new StationBlockOptions { ChainFrom = "rock", Most = true, CellsWide = wide, CellsHigh = high });
StationBlockPlan slowSmall = SlowChain(1, 1), slowHigh = SlowChain(1, 2), slowWide = SlowChain(2, 1);
Console.WriteLine($"   slow chain: {slowSmall.Production!.Machines} / {slowHigh.Production!.Machines} / {slowWide.Production!.Machines} machines, {slowWide.Production.Variant}");
Check("chain: more cells hold more machines", BlockFault(slowHigh, "plant") == null && BlockFault(slowWide, "plant") == null
    && slowHigh.Production.Machines > slowSmall.Production.Machines && slowWide.Production.Machines > slowSmall.Production.Machines);
Check("chain: more than a station can deliver is refused with what would fit",
    chainPlanner.Plan(polish, "gem", new StationBlockOptions { ChainFrom = "rock", ChainPerMin = 5000 }).Production is { Ok: false, Failure: "belt_limit", Fits: > 60 });
Check("chain: the dialog learns which raws a chain can start from", chainPlanner.Plan(polish, "gem", new StationBlockOptions { StationsOnly = true }).ChainRaws.SequenceEqual(new[] { "rock" }));
RecipeProto salty = BlockRecipe("salty", 2, new[] { Solid("gear", 1) }, Solid("steel", 1), Liquid("brine", 10));
StationBlockPlan onSiteFluid = blockPlanner.Plan(salty, null, new StationBlockOptions { Machines = 3 });
Check("block: a fluid made on site gets an open pipe instead of a station", BlockFault(onSiteFluid, "plant") == null
    && StationOf(onSiteFluid, "request:brine") is { Included: false } && CountOf(onSiteFluid, "train-stop") == 2);
Check("block: a solid made on site needs its station", blockPlanner.Plan(BlockRecipe("x", 2, new[] { Solid("gear", 1) }, Solid("brine", 1)), null,
    new StationBlockOptions { Machines = 2 }).Production is { Ok: false, Failure: "missing_station", FailureItem: "brine" });
Check("block: an export without building sizes says so", new StationBlockPlanner(bpGroups, bpStations, new HashSet<string>(), new ProductionCatalog {
    Crafters = new List<CrafterProto>(), Logistics = new Dictionary<string, LogisticProto>(), Modules = new Dictionary<string, ModuleProto>(),
    Items = new Dictionary<string, ItemProto>(), Fluids = new Dictionary<string, FluidProto>(), Recipes = new Dictionary<string, RecipeProto>(), CanBuild = _ => true
}).Plan(simple, null, new StationBlockOptions { Machines = 2 }).Production is { Failure: "old_mod" });
RecipeProto hot = BlockRecipe("hot", 2, new[] { Solid("gear", 1) }, new RecipeIo { Name = "steam", Type = "fluid", Amount = 10, MaxTemperature = 200 });
Check("block: the station matches the temperature the recipe needs",
    StationOf(blockPlanner.Plan(hot, null, new StationBlockOptions()), "request:steam").Station == Unload("[fluid=steam]150°C"));
StationBlockPlanner steamPlanner = new StationBlockPlanner(TrainGroupIndex.Empty, new Dictionary<string, int> {
    [Load("[fluid=steam]")] = 9, [Unload("[fluid=steam]")] = 9, [Load("[fluid=steam]250°C")] = 1, [Unload("[fluid=steam]250°C")] = 1
}, new HashSet<string>());
static RecipeIo Steam(double? min = null, double? made = null) => new RecipeIo { Name = "steam", Type = "fluid", Amount = 10, MinTemperature = min, Temperature = made };
Check("block: a station that names the right temperature beats the plain name",
    StationOf(steamPlanner.Plan(BlockRecipe("hot", 2, new[] { Solid("gear", 1) }, Steam(min: 250)), null, new StationBlockOptions()), "request:steam").Station == Unload("[fluid=steam]250°C")
    && StationOf(steamPlanner.Plan(BlockRecipe("any", 2, new[] { Solid("gear", 1) }, Steam()), null, new StationBlockOptions()), "request:steam").Station == Unload("[fluid=steam]")
    && StationOf(steamPlanner.Plan(BlockRecipe("boil", 2, new[] { Steam(made: 250) }, Solid("coal", 1)), null, new StationBlockOptions()), "deliver:steam").Station == Load("[fluid=steam]250°C"));
Check("blueprint: the roboport is clear of the poles for every kind of lowest station", new[] { "~steam", "coal" }.All(w =>
    BlueprintOf(blockPlanner.Plan(BpRecipe("low", new[] { "gear" }, w), null, new StationBlockOptions { Trains = false })) is JsonObject low
    && EntitiesOf(low, "medium-electric-pole").All(p => !TilesOf(EntitiesOf(low, "py-ze")[0]).Contains(TilesOf(p)[0]))));

// --------------------------------------------------------------------------
// Testlauf: Auftrag, Auswertung und vor allem das Aufraeumen. Factorio selbst
// braucht es dafuer nicht.
// --------------------------------------------------------------------------
StationBlockPlan tested = blockPlanner.Plan(simple, null, new StationBlockOptions { Machines = 2 });
double craftsPerMin = tested.Production!.Buildings.First(b => b.Name == tested.Production.Building).CraftsPerMin * tested.Production.Load;
BlockTestReport Measured(string phase, double[] crafts, double delivered, double stored, string problems = "{}") => BlockTestReport.Read(tested, JsonDocument.Parse(JsonSerializer.Serialize(new {
    phase, minutes = 4, totalMinutes = 9,
    machines = crafts.Select(c => new {
        name = "plant", main = true, x = 1, y = 2, crafts = c * craftsPerMin * 4, samples = 100, last = c > 0 ? "working" : "no_ingredients",
        status = new Dictionary<string, int> { ["working"] = 40, ["item_ingredient_shortage"] = 60 }, missing = new Dictionary<string, int> { ["steel"] = 55 }
    }),
    stations = new[] { new { item = "gear", type = "item", role = "deliver", amount = delivered } }, stock = new Dictionary<string, double> { ["gear"] = stored }
}).Replace("\"machines\"", $"\"problems\":{problems},\"machines\"")).RootElement);
double gears = tested.Production.Flows.First(f => f.Item == "gear" && f.Role == BlockStation.Deliver).PerMin * 4;
Check("block test: a block that does what was planned is fine", Measured("done", new[] { 1.0, 1.0 }, gears, 0) is { Verdict: "ok", Machines: 2, Working: 2, Causes.Count: 0 } asPlanned
    && Math.Abs(asPlanned.Load - 1) < 1e-9 && Math.Abs(asPlanned.Outputs[0].Actual - asPlanned.Outputs[0].Planned!.Value) < 1e-9);
Check("block test: slow machines are grouped with what they wait for", Measured("done", new[] { 0.4, 0.4 }, gears * 0.4, 0) is { Verdict: "slow", Working: 2 } slowBlock
    && slowBlock.Causes is [{ Count: 2, Status: "item_ingredient_shortage", Missing: ["steel"] }]);
Check("block test: full speed with too little product is not fine", Measured("done", new[] { 1.0, 1.0 }, gears * 0.5, 0) is { Verdict: "slow", Outputs: [{ Short: true }] });
Check("block test: standing machines are not called slow", Measured("done", new[] { 0.0, 0.0 }, 0, 0).Working == 0);
Check("block test: goods that never reach the station are a problem", Measured("done", new[] { 1.0, 1.0 }, 0, gears) is { Verdict: "problems", Problems: [{ Code: "not_delivered", Name: "gear" }] });
Check("block test: the same problem is listed once with its number", Measured("done", new[] { 1.0, 1.0 }, gears, 0,
    """[{"code":"unbuilt","name":"pipe","x":1,"y":1},{"code":"unbuilt","name":"pipe","x":2,"y":1}]""").Problems is [{ Code: "unbuilt", Name: "pipe", Count: 2 }]);
Check("block test: a station name cannot break out of the Lua string", BlockTestJob.LuaString("a]=]b]==]") is string literal && literal.StartsWith("[===[") && literal.EndsWith("]===]"));
Check("block test: a plan without machines is refused", ((Func<bool>)(() => {
    try { _ = new BlockTestJob(blockPlanner.Plan(simple, null, new StationBlockOptions()), null); return false; } catch(ArgumentException) { return true; }
}))());

string choicesDb = Path.Combine(Path.GetTempPath(), "fdash-choices-" + Guid.NewGuid().ToString("N") + ".db");
try {
    // Fuer die gemerkte Auswahl braucht der Dienst nur seine Datenbank.
    SupplyChainService NewService() => new SupplyChainService(Options.Create(new StorageOptions { DbPath = choicesDb }), null!, null!, null!, null!);
    SupplyChainService store = NewService();
    await store.InitializeAsync();
    await store.RememberChoiceAsync("nauvis", "request:water", new WareChoice(Source: "make"));
    await store.RememberChoiceAsync("nauvis", "request:water", new WareChoice(Include: false, Station: "well", Trains: 2));
    await store.RememberChoiceAsync("nauvis", "request:coal", new WareChoice(Source: "station"));
    await store.RememberChoiceAsync("nauvis", "deliver:ash", new WareChoice(Byproduct: "overflow"));
    await store.RememberChoiceAsync("nauvis", "deliver:ash", new WareChoice(Byproduct: "drain"));
    SavedBlueprints NewSaved() => new SavedBlueprints(Options.Create(new StorageOptions { DbPath = choicesDb }));
    StationBlockOptions reported = new StationBlockOptions { Machines = 6, Sources = Making("water"), Remembered = new Dictionary<string, WareChoice> { ["request:water"] = new WareChoice(Trains: 2) } };
    int reportId = await NewSaved().AddReportAsync("nauvis", staged, new { recipe = "plain" }, reported, 4, "ugly");
    int laterId = await NewSaved().AddExpansionAsync("nauvis", staged);
    SavedBlueprintDetails report = (await NewSaved().GetAsync(reportId))!;
    StationBlockOptions again = JsonSerializer.Deserialize<StationBlockOptions>(report.Details!.Value.GetProperty("options"), SavedBlueprints.Web)!;
    Check("saved: a report keeps the settings, the result and the remembered choices", report is { Kind: "report", Note: "ugly", Initial: 4, Recipe: "plain" } && report.Blueprint == staged.Blueprint
        && again.Machines == 6 && again.Sources["water"] == "make" && again.Remembered["request:water"].Trains == 2
        && report.Details.Value.GetProperty("plan").GetProperty("production").GetProperty("machines").GetInt32() == staged.Production!.Machines
        && !report.Details.Value.GetProperty("plan").TryGetProperty("blueprint", out _));
    Check("saved: the full block of a first stage is kept once and can be removed", await NewSaved().AddExpansionAsync("nauvis", staged) == laterId
        && (await NewSaved().GetAsync(laterId))!.Blueprint == staged.Expansion && (await NewSaved().ListAsync()).Count == 2
        && await NewSaved().DeleteAsync(laterId) && !await NewSaved().DeleteAsync(laterId) && (await NewSaved().ListAsync("expansion")).Count == 0);
    SupplyChainService restarted = NewService();
    await restarted.InitializeAsync();
    Dictionary<string, WareChoice> choices = await restarted.GetChoicesAsync("nauvis");
    Check("remembered: the latest choice per ware survives a restart", choices.Count == 3 && choices["request:water"] == new WareChoice(false, "well", "make", Trains: 2)
        && choices["deliver:ash"] == new WareChoice(Byproduct: "drain") && (await restarted.GetChoicesAsync("vulcanus")).Count == 0);
    await restarted.SetFlagAsync("nauvis", "water", SupplyChainService.FlagLater, true);
    bool kept = (await restarted.GetChoicesAsync("nauvis"))["request:water"].Source == "make";
    await restarted.SetFlagAsync("nauvis", "water", SupplyChainService.FlagOnSite, true);
    choices = await restarted.GetChoicesAsync("nauvis");
    Check("remembered: marking a ware as on-site replaces the older choice of its source", kept && choices["request:water"] == new WareChoice(Station: "well", Trains: 2)
        && choices["request:coal"].Source == "station");
} finally {
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    foreach(string file in new[] { choicesDb, choicesDb + "-wal", choicesDb + "-shm" }) File.Delete(file);
}

string labRoot = Path.Combine(Path.GetTempPath(), "fdash-test-" + Guid.NewGuid().ToString("N")), realRoot = FactorioSandbox.Root;
try {
    FactorioSandbox.Root = Path.Combine(labRoot, "runs");
    string game = Path.Combine(labRoot, "game", "bin", "x64", "factorio.exe"), modsSource = Path.Combine(labRoot, "mods");
    Directory.CreateDirectory(Path.GetDirectoryName(game)!);
    Directory.CreateDirectory(Path.Combine(modsSource, "unpacked", "scripts"));
    File.WriteAllText(Path.Combine(modsSource, "big_1.0.0.zip"), "mod");
    File.WriteAllText(Path.Combine(modsSource, "locked_1.0.0.zip"), "mod");
    File.SetAttributes(Path.Combine(modsSource, "locked_1.0.0.zip"), FileAttributes.ReadOnly);
    File.WriteAllText(Path.Combine(modsSource, "unpacked", "info.json"), "{}");
    File.WriteAllText(Path.Combine(modsSource, "unpacked", "scripts", "a.lua"), "");
    File.WriteAllText(Path.Combine(modsSource, "mod-list.json"), """{"mods":[{"name":"base","enabled":true},{"name":"fdash-exporter","enabled":true}]}""");
    string listBefore = File.ReadAllText(Path.Combine(modsSource, "mod-list.json"));
    FactorioSandbox box = new FactorioSandbox(game, modsSource);
    new BlockTestJob(tested, null).WriteTo(box.ScenarioFolder);
    string boxMods = Path.Combine(box.Folder, "mods");
    Check("block test: the instance gets the mods, its scenario and no exporter", File.Exists(Path.Combine(boxMods, "big_1.0.0.zip")) && File.Exists(Path.Combine(boxMods, "unpacked", "scripts", "a.lua"))
        && File.Exists(Path.Combine(box.ScenarioFolder, "control.lua")) && File.Exists(Path.Combine(box.ScenarioFolder, "job.lua"))
        && JsonNode.Parse(File.ReadAllText(Path.Combine(boxMods, "mod-list.json")))!["mods"]!.AsArray().Any(m => (string?)m!["name"] == "fdash-exporter" && !(bool)m["enabled"]!));
    box.Dispose();
    Check("block test: nothing is left of the instance, the mods stay as they were", box.Clean && !Directory.Exists(FactorioSandbox.Root)
        && File.ReadAllText(Path.Combine(modsSource, "big_1.0.0.zip")) == "mod" && File.ReadAllText(Path.Combine(modsSource, "mod-list.json")) == listBefore
        && (File.GetAttributes(Path.Combine(modsSource, "locked_1.0.0.zip")) & FileAttributes.ReadOnly) != 0);

    // Ein abgestuerztes Dashboard: sein Prozess fehlt, sein Ordner liegt noch da.
    string left = Path.Combine(FactorioSandbox.Root, "left"), foreign = Path.Combine(FactorioSandbox.Root, "foreign");
    Directory.CreateDirectory(Path.Combine(left, "write"));
    File.WriteAllText(Path.Combine(left, "owner.json"), """{"Dashboard":{"Pid":2147483000,"Started":1},"Factorio":{"Pid":2147483001,"Started":1}}""");
    // Eine wiederverwendete Prozessnummer darf nicht als das alte Dashboard durchgehen, und schon gar nicht beendet werden.
    string reused = Path.Combine(FactorioSandbox.Root, "reused");
    Directory.CreateDirectory(reused);
    string self = JsonSerializer.Serialize(new { Pid = Environment.ProcessId, Started = 1 });
    File.WriteAllText(Path.Combine(reused, "owner.json"), "{\"Dashboard\":" + self + ",\"Factorio\":" + self + "}");
    Directory.CreateDirectory(foreign);
    Check("block test: folders of a dead dashboard are removed, a fresh one without a note is left alone",
        FactorioSandbox.Sweep(NullLogger.Instance) == 2 && !Directory.Exists(left) && !Directory.Exists(reused) && Directory.Exists(foreign));

    // Ein Prozess, der nur wartet, spielt erst das fremde Dashboard und dann die uebrig gebliebene Instanz.
    using(System.Diagnostics.Process waiting = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            OperatingSystem.IsWindows() ? "ping" : "sleep", OperatingSystem.IsWindows() ? "-n 60 127.0.0.1" : "60") { RedirectStandardOutput = true, UseShellExecute = false })!) {
        string mark = JsonSerializer.Serialize(new { Pid = waiting.Id, Started = waiting.StartTime.ToUniversalTime().Ticks }), dead = """{"Pid":2147483000,"Started":1}""";
        Directory.CreateDirectory(left);
        File.WriteAllText(Path.Combine(left, "owner.json"), "{\"Dashboard\":" + mark + ",\"Factorio\":" + dead + "}");
        Check("block test: the test of another running dashboard is left alone", FactorioSandbox.Sweep(NullLogger.Instance) == 0 && Directory.Exists(left) && !waiting.HasExited);
        File.WriteAllText(Path.Combine(left, "owner.json"), "{\"Dashboard\":" + dead + ",\"Factorio\":" + mark + "}");
        Check("block test: an instance whose dashboard died is stopped", FactorioSandbox.Sweep(NullLogger.Instance) == 1 && !Directory.Exists(left) && waiting.WaitForExit(5000));
        if(!waiting.HasExited) waiting.Kill();
    }
} finally {
    FactorioSandbox.Root = realRoot;
    foreach(string f in Directory.GetFiles(labRoot, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
    Directory.Delete(labRoot, true);
}

// --------------------------------------------------------------------------
// Namen aus dem Spiel: Sprachdateien von Spiel und Mods plus data-raw-dump.json
// --------------------------------------------------------------------------
string namesDir = Path.Combine(Path.GetTempPath(), "fdash-names-" + Guid.NewGuid().ToString("N"));
try {
    string gameData = Path.Combine(namesDir, "data"), gameMods = Path.Combine(namesDir, "mods"), rawDump = Path.Combine(namesDir, "dump.json");
    void locale(string file, string text) {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }
    void zipped(string mod, string text, string path = "locale/en/names.cfg") {
        using(System.IO.Compression.ZipArchive zip = System.IO.Compression.ZipFile.Open(Path.Combine(gameMods, mod + ".zip"), System.IO.Compression.ZipArchiveMode.Create))
        using(StreamWriter w = new StreamWriter(zip.CreateEntry($"{mod}/{path}").Open())) w.Write(text);
    }
    locale(Path.Combine(gameData, "base", "locale", "en", "base.cfg"), """
        ; Kommentar
        [item-name]
        iron-plate=Iron plate
        filled-barrel=__1__ barrel
        [item-description]
        iron-plate=Not the name
        [fluid-name]
        water=Water
        [entity-name]
        stone-furnace=Stone furnace
        [equipment-name]
        night-vision=Nightvision
        [recipe-name]
        recycling=__1__ recycling
        py-void=Void __1__
        smelt=Smelt __ITEM__iron-plate__
        [technology-name]
        mining-productivity=[color=red]Mining[/color] productivity
        """);
    locale(Path.Combine(gameData, "base", "locale", "de", "base.cfg"), "[item-name]\niron-plate=Eisenplatte\n");
    Directory.CreateDirectory(gameMods);
    zipped("ores_1.9.0", "[item-name]\nsb-grade-04=Old name\n");
    zipped("ores_1.10.0", "\uFEFF[item-name]\r\nsb-grade-04=Antimony (grade 4)\r\n[recipe-name]\r\namount=(__1__ ×) __2__\r\n");
    zipped("switched-off_1.0.0", "[item-name]\niron-plate=Wrong\n");
    zipped("examples_1.0.0", "[item-name]\niron-plate=Wrong too\n", "sub/locale/en/names.cfg");
    File.WriteAllText(Path.Combine(gameMods, "broken_1.0.0.zip"), "not a zip");
    File.WriteAllText(Path.Combine(gameMods, "mod-list.json"), """{"mods":[{"name":"base","enabled":true},{"name":"switched-off","enabled":false}]}""");
    File.WriteAllText(rawDump, """
        {"item":{"water-barrel":{"type":"item","localised_name":["item-name.filled-barrel",["fluid-name.water"]],"icons":[{"localised_name":"nested"}]},
                 "furnace-item":{"place_result":"stone-furnace"},
                 "missing-barrel":{"localised_name":["item-name.filled-barrel",["fluid-name.unknown"]]}},
         "tile":{"iron-plate":{"localised_name":"A tile"}},
         "recipe":{"plates":{"localised_name":["?",["recipe-name.plates"],["recipe-name.amount",10,["item-name.iron-plate"]]]},
                   "iron-plate-pyvoid":{"localised_name":["recipe-name.py-void",["?",["item-name.nothing"],""]]},
                   "plain":{"localised_name":["","Plain ",["fluid-name.water"]]}}}
        """);
    GameNames gameNames(string? language = null, string? dump = null) => new GameNames(Options.Create(new IconOptions {
        FactorioDataPath = gameData, ModsPath = gameMods, DataRawDumpPath = dump ?? rawDump, Language = language
    }), NullLogger<GameNames>.Instance);
    GameNames game = gameNames();
    Check("names: item of a mod, newest version wins", game.Item("sb-grade-04") == "Antimony (grade 4)");
    Check("names: switched-off mods and nested folders do not count", game.Item("iron-plate") == "Iron plate");
    Check("names: composed name", game.Item("water-barrel") == "Water barrel");
    Check("names: fluid", game.Item("water") == "Water");
    Check("names: item is called like the building it places", game.Item("furnace-item") == "Stone furnace");
    Check("names: equipment", game.Item("night-vision") == "Nightvision");
    Check("names: unknown item and missing part give no name", game.Item("nope") == null && game.Item("missing-barrel") == null);
    Check("names: first translatable choice with amount", game.Recipe("plates", null) == "(10 ×) Iron plate");
    Check("names: text parts", game.Recipe("plain", null) == "Plain Water");
    Check("names: item inside a text", game.Recipe("smelt", null) == "Smelt Iron plate");
    Check("names: recipe without a name is called like its product", game.Recipe("sb-grade-04", "sb-grade-04") == "Antimony (grade 4)" && game.Recipe("x", null) == null);
    Check("names: recycling and void recipes name their source",
        game.Recipe("iron-plate-recycling", "water") == "Iron plate recycling" && game.Recipe("iron-plate-pyvoid", "water") == "Void Iron plate");
    Check("names: technology with level, without colour tags", game.Technology("mining-productivity-3") == "Mining productivity 3");
    Check("names: other language", gameNames("de").Item("iron-plate") == "Eisenplatte");
    Check("names: works without the dump", gameNames(dump: Path.Combine(namesDir, "none.json")).Item("iron-plate") == "Iron plate");
} finally {
    if(Directory.Exists(namesDir)) Directory.Delete(namesDir, true);
}

Console.WriteLine($"\n{(failures == 0 ? "ALL PASSED" : failures + " FAILED")}");
return failures;

/// <summary>Kein RCON konfiguriert — Auto-Research bleibt Preview.</summary>
file sealed class NoControl : IGameControl {
    public bool Available => false;
    public Task<string> SetResearchAsync(string tech, CancellationToken ct) =>
        throw new InvalidOperationException("not available");
    public Task<string> QueueResearchAsync(string tech, CancellationToken ct) =>
        throw new InvalidOperationException("not available");
    public Task ExportPrototypesAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<string> GiveBlueprintAsync(string blueprint, string? player, CancellationToken ct) =>
        throw new InvalidOperationException("not available");
    public Task<string> StoreBlueprintAsync(string blueprint, CancellationToken ct) =>
        throw new InvalidOperationException("not available");
}

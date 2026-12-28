using Fdash.Analysis;
using Fdash.Analysis.Blueprints;
using Fdash.Collector;
using Fdash.Core;
using Fdash.Rcon;
using Fdash.Storage;
using Fdash.Api;
using Fdash.Api.BlockTest;

WebApplicationOptions webOpts = new() {
    ContentRootPath = AppContext.BaseDirectory,
    Args = args
};
WebApplicationBuilder builder = WebApplication.CreateBuilder(webOpts);

// Geheimnisse (vor allem das RCON-Passwort) gehoeren nicht ins Repo.
// appsettings.Local.json ist per .gitignore ausgeschlossen; alternativ geht
// jede Einstellung als Umgebungsvariable, z. B. Collector__RconPassword.
builder.Configuration
    .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.Local.json"), optional: true, reloadOnChange: true)
    .AddEnvironmentVariables();

// --- Optionen ---
builder.Services.Configure<CollectorOptions>(builder.Configuration.GetSection("Collector"));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection("Storage"));
builder.Services.Configure<IconOptions>(builder.Configuration.GetSection("Icons"));
builder.Services.Configure<McpOptions>(builder.Configuration.GetSection("Mcp"));
builder.Services.Configure<BlockTestOptions>(builder.Configuration.GetSection("BlockTest"));

// --- Infrastruktur ---
builder.Services.AddSingleton(sp => {
    CollectorOptions o = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CollectorOptions>>().Value;
    return new RconClient(new RconOptions { Host = o.Host, Port = o.RconPort, Password = o.RconPassword });
});
// GameLink waehlt den Transportweg zum Mod (Datei oder RCON) und ist zugleich
// der einzige schreibende Pfad ins Spiel.
builder.Services.AddSingleton<GameLink>();
builder.Services.AddSingleton<ISnapshotSource>(sp => sp.GetRequiredService<GameLink>());
builder.Services.AddSingleton<IGameControl>(sp => sp.GetRequiredService<GameLink>());
builder.Services.AddSingleton(sp => {
    StorageOptions o = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<StorageOptions>>().Value;
    return new SqliteTimeSeriesStore(o);
});
builder.Services.AddSingleton<ITimeSeriesStore>(sp => sp.GetRequiredService<SqliteTimeSeriesStore>());
builder.Services.AddSingleton<ISnapshotBus, SnapshotBus>();
builder.Services.AddSingleton<DiscoveryService>();
builder.Services.AddSingleton<PrototypeExporter>();
builder.Services.AddSingleton<StallDetector>();
builder.Services.AddSingleton<AutoResearchService>();
builder.Services.AddSingleton<IconService>();
builder.Services.AddSingleton<GameNames>();

// --- Analyse (Fdash.Analysis) ---
// Reihenfolge der IDerivedJob-Registrierung ist die Ausfuehrungsreihenfolge:
// die Problem-Rangliste liest die Zug-Dauer aus trains_derived.
builder.Services.AddSingleton<SnapshotView>();
builder.Services.AddSingleton<TrendCalculator>();
builder.Services.AddSingleton<TrainWatcher>();
builder.Services.AddSingleton<TechLedger>();
builder.Services.AddSingleton<BottleneckAnalyzer>();
builder.Services.AddSingleton<ProblemAnalyzer>();
builder.Services.AddSingleton<IDerivedJob, TechLedgerJob>();
builder.Services.AddSingleton<IDerivedJob, TrainDerivedJob>();
builder.Services.AddSingleton<IDerivedJob, BottleneckDerivedJob>();
builder.Services.AddSingleton<IDerivedJob, ProblemsDerivedJob>();

// --- Supply Chain Planner ---
builder.Services.AddSingleton<SupplyChainService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SupplyChainService>());
builder.Services.AddSingleton<SavedBlueprints>();
builder.Services.AddSingleton<ProductionPlanner>();
builder.Services.AddSingleton<BlockTestService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BlockTestService>());

// --- Hosted Services ---
builder.Services.AddHostedService<CollectorService>();
builder.Services.AddHostedService<RollupService>();
builder.Services.AddHostedService<SnapshotRelay>();

// --- MCP (Model Context Protocol) ---
// Laeuft im selben Prozess wie das Dashboard, weil hier die Daten schon liegen:
// ein Tool-Aufruf liest den Bus und die Zeitreihe und kostet im Spiel nichts.
McpOptions mcpOptions = builder.Configuration.GetSection("Mcp").Get<McpOptions>() ?? new McpOptions();
if(mcpOptions.Enabled) {
    builder.Services
        .AddMcpServer(o => {
            o.ServerInfo = new ModelContextProtocol.Protocol.Implementation {
                Name = "factorio-dashboard", Version = "0.2.0"
            };
        })
        .WithHttpTransport()
        .WithToolsFromAssembly();
}

// --- Web ---
builder.Services.AddSignalR();
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins("http://localhost:5173").AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

WebApplication app = builder.Build();

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapHub<DashboardHub>("/hub");

// Streamable HTTP unter /mcp — Anbindung z. B. mit
//   claude mcp add --transport http fdash http://localhost:5000/mcp
if(mcpOptions.Enabled) app.MapMcp("/mcp");

// --- REST (Plan §7) ---
app.MapGet("/api/snapshots", (ISnapshotBus bus) =>
    Results.Json(bus.All().Where(kv => !SnapshotRelay.ServerOnly(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value)));

app.MapGet("/api/snapshots/{job}", (string job, ISnapshotBus bus) => {
    Snapshot? s = bus.Latest(job);
    return s == null ? Results.NotFound() : Results.Json(s);
});

app.MapGet("/api/series", async (string saveId, string metric, string? labels,
        long from, long to, string? resolution, ITimeSeriesStore store, CancellationToken ct) => {
    Resolution res = resolution switch {
        "minute" => Resolution.Minute,
        "quarter" => Resolution.Quarter,
        "hour" => Resolution.Hour,
        _ => Resolution.Raw
    };
    IReadOnlyList<Sample> data = await store.QueryAsync(saveId, metric, labels, from, to, res, ct);
    return Results.Json(data.Select(s => new { s.Ts, s.Value }));
});

// Auto-Research: Toggle, Audit, Preview (Plan §6)
app.MapGet("/api/research/audit", (AutoResearchService ar) => Results.Json(ar.Audit));
app.MapPost("/api/research/toggle", (bool enabled, AutoResearchService ar) => {
    ar.Enabled = enabled;
    return Results.Json(new { enabled = ar.Enabled });
});

// Eine bestimmte Forschung aus dem Planner starten oder hinten an die Warteschlange haengen.
// Der Mod meldet die Warteschlange nur ab und zu; bis dahin gilt, was das Spiel beim letzten Einreihen geantwortet hat.
(long At, List<string?> Queue) answered = (0, new List<string?>());
app.MapGet("/api/research/queue", (SnapshotView view, IGameControl game, string? surface) => {
    JobPayload? state = view.Get("research_state", surface ?? view.PrimarySurface);
    (long at, List<string?> queue) = answered;
    if(state != null && state.Ts > at) queue = Json.Array(state.Data, "queue").Select(q => q.GetString()).ToList();
    return Results.Json(new { canWrite = game.Available, queue });
});
app.MapPost("/api/research/start", async (HttpRequest req, IGameControl game, CancellationToken ct) => {
    StartResearchRequest? body = await req.ReadFromJsonAsync<StartResearchRequest>();
    if(body == null || string.IsNullOrWhiteSpace(body.Tech)) return Results.BadRequest("tech required");
    if(!game.Available) return Results.Json(new { result = "rejected", reason = "no_rcon" });
    try {
        string answer = await game.QueueResearchAsync(body.Tech, ct);
        if(answer.StartsWith('{')) {
            System.Text.Json.JsonElement reply = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(answer);
            answered = (DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Json.Array(reply, "queue").Select(q => q.GetString()).ToList());
            return Results.Content(answer, "application/json");
        }
        // Ein Mod vor 0.7.0 kann nur eine leere Warteschlange fuellen.
        answer = await game.SetResearchAsync(body.Tech, ct);
        return answer.StartsWith('{') ? Results.Content(answer, "application/json") : Results.Json(new { result = "rejected", reason = "mod_too_old" });
    } catch(Exception ex) when(ex is RconException or IOException or System.Net.Sockets.SocketException) {
        app.Logger.LogWarning(ex, "Starting a research from the planner failed");
        return Results.Json(new { result = "rejected", reason = "game_offline" });
    } catch(ArgumentException) {
        return Results.BadRequest("invalid technology name");
    }
});

// Item-Icons aus Base-Data + Mod-Zips (Plan §10.6, F12)
app.MapGet("/api/icon/{name}", (string name, IconService icons, PrototypeExporter proto) => {
    byte[]? png = icons.GetIcon(name, proto.IconStems);
    if(png == null || png.Length == 0) return Results.NotFound();
    return Results.File(png, "image/png");
});

// Namen aus dem Spiel zu den internen Namen. Was fehlt, zeigt das Frontend mit dem internen Namen.
app.MapGet("/api/names", (GameNames names, PrototypeExporter proto) => {
    Dictionary<string, string> named(IEnumerable<string> ids, Func<string, string?> name) =>
        ids.Distinct().Select(i => (Id: i, Name: name(i))).Where(n => n.Name != null && n.Name != n.Id).ToDictionary(n => n.Id, n => n.Name!);
    return Results.Json(new {
        ready = proto.Loaded,
        language = names.Language,
        items = named(proto.Items.Keys.Concat(proto.FluidNames).Concat(proto.Recipes.Values.SelectMany(r => r.Ingredients.Concat(r.Products)).Select(i => i.Name)), names.Item),
        buildings = named(proto.Crafters.Select(c => c.Name), names.Building),
        recipes = named(proto.Recipes.Keys, r => names.Recipe(r, proto.Recipes[r].MainProduct ?? (proto.Recipes[r].Products.Count == 1 ? proto.Recipes[r].Products[0].Name : null))),
        technologies = named(proto.Technologies.Keys, names.Technology)
    });
});

// Statische Rezept-Struktur fuer den Item-Abhaengigkeitsgraphen (pro Save konstant).
app.MapGet("/api/graph/meta", (PrototypeExporter proto) => Results.Json(new {
    recipes = proto.Recipes.Values.Select(r => new {
        name = r.Name,
        energy = r.EnergyRequired,
        ingredients = r.Ingredients.Select(i => new { name = i.Name, type = i.Type, amount = i.Amount }),
        products = r.Products.Select(p => new { name = p.Name, type = p.Type, amount = p.Amount }),
    }),
    oreItems = proto.OreItems,
    fluidNames = proto.FluidNames
}));

// Health inkl. Transportweg und Mod-Zustand — der erste Anlaufpunkt, wenn im
// Dashboard nichts ankommt.
app.MapGet("/api/health", async (GameLink link, PrototypeExporter proto, CancellationToken ct) => {
    string? modStatus = null;
    try { modStatus = await link.ModStatusAsync(ct); } catch { /* RCON optional */ }
    return Results.Json(new {
        status = "ok",
        transport = link.Description,
        canWrite = link.Available,
        prototypesLoaded = proto.Loaded,
        mod = modStatus
    });
});

// --- Supply Chain Planner ---
app.MapGet("/api/supply-chain", async (SupplyChainService sc) => Results.Json(await sc.ListAsync()));

app.MapGet("/api/supply-chain/{id:int}", async (int id, SupplyChainService sc) => {
    var chain = await sc.GetAnnotatedAsync(id);
    return chain == null ? Results.NotFound() : Results.Json(chain);
});

app.MapPost("/api/supply-chain", async (HttpRequest req, SupplyChainService sc) => {
    var body = await req.ReadFromJsonAsync<CreateChainRequest>();
    if (body == null || string.IsNullOrWhiteSpace(body.TargetItem)) return Results.BadRequest("targetItem required");
    var chain = await sc.CreateAsync(body.TargetItem, body.RecipeName ?? body.TargetItem, body.Surface ?? "nauvis", body.TargetPerMin);
    return Results.Json(chain);
});

app.MapPut("/api/supply-chain/{id:int}", async (int id, HttpRequest req, SupplyChainService sc) => {
    var body = await req.ReadFromJsonAsync<UpdateChainRequest>();
    if (body == null) return Results.BadRequest();
    bool ok = await sc.UpdateAsync(id, body.Name, body.TargetItem, body.RecipeName, body.TargetPerMin);
    return ok ? Results.Ok() : Results.NotFound();
});

app.MapPut("/api/supply-chain/{id:int}/nodes", async (int id, HttpRequest req, SupplyChainService sc) => {
    var body = await req.ReadFromJsonAsync<ReplaceNodesRequest>();
    if (body == null) return Results.BadRequest();
    await sc.ReplaceNodesAsync(id, body.Nodes ?? new List<SupplyNode>());
    // Gleich mit neuem Zustand zurueck: eine Rezeptwahl aendert auch andere Zeilen.
    SupplyChainDto? chain = await sc.GetAnnotatedAsync(id);
    return chain == null ? Results.NotFound() : Results.Json(chain);
});

app.MapPost("/api/supply-chain/{id:int}/breakdown", async (int id, SupplyChainService sc) => {
    SupplyChainDto? chain = await sc.GetAsync(id);
    if(chain == null) return Results.NotFound();
    List<string> missing = sc.MissingData(chain.Surface);
    if(missing.Count > 0) {
        return Results.Json(new { error = "game_data_missing", missing }, statusCode: StatusCodes.Status409Conflict);
    }
    BreakdownResult? result = await sc.BreakdownAsync(id);
    return result == null ? Results.NotFound() : Results.Json(result);
});

// Bauliste ueber mehrere Chains; ohne `chains` ueber alle der Oberflaeche.
app.MapGet("/api/supply-chain/build-list", async (string? surface, string? chains, SupplyChainService sc) => {
    HashSet<int>? only = null;
    if(chains != null) {
        only = new HashSet<int>();
        foreach(string part in chains.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
            if(int.TryParse(part, out int id)) only.Add(id);
        }
    }
    BuildListResult? list = await sc.BuildListAsync(surface ?? "nauvis", only);
    return list == null
        ? Results.Json(new { error = "prototypes_not_loaded" }, statusCode: StatusCodes.Status503ServiceUnavailable)
        : Results.Json(list);
});

// Stations-Blueprint fuer ein Rezept: Vorschau mit allen Namen und der fertige String.
app.MapPost("/api/supply-chain/blueprint", async (HttpRequest req, SupplyChainService sc, CancellationToken ct) => {
    BlueprintRequest? body = await req.ReadFromJsonAsync<BlueprintRequest>();
    if(body == null || string.IsNullOrWhiteSpace(body.Recipe)) return Results.BadRequest("recipe required");
    StationBlockPlan? plan = await sc.BlueprintAsync(body.Surface ?? "nauvis", body.Recipe, body.Item, body.Options, false, ct);
    return plan == null ? Results.NotFound() : Results.Json(plan);
});

// Derselbe Blueprint direkt ins Spiel. Er wird nicht entgegengenommen, sondern liegt noch von der
// Vorschau hier: so kommt nur ins Spiel, was das Dashboard selbst gebaut hat.
app.MapPost("/api/supply-chain/blueprint/send", async (HttpRequest req, SupplyChainService sc, IGameControl game, CancellationToken ct) => {
    BlueprintRequest? body = await req.ReadFromJsonAsync<BlueprintRequest>();
    if(body == null || string.IsNullOrWhiteSpace(body.Recipe) || body.Target is not ("hand" or "library")) {
        return Results.BadRequest("recipe and target (hand | library) required");
    }
    StationBlockPlan? plan = await sc.BlueprintAsync(body.Surface ?? "nauvis", body.Recipe, body.Item, body.Options, true, ct);
    if(plan == null) return Results.NotFound();
    string? blueprint = body.Stage switch { null => plan.Blueprint, "starter" => plan.Starter?.Blueprint, "expansion" => plan.Expansion, _ => null };
    return blueprint == null ? Results.Json(new { result = "rejected", reason = plan.Error ?? "no_stage" }) : await sendToGame(blueprint, body.Target, body.Player, game, ct);
});

async Task<IResult> sendToGame(string blueprint, string target, string? player, IGameControl game, CancellationToken ct) {
    if(!game.Available) return Results.Json(new { result = "rejected", reason = "no_rcon" });
    try {
        string answer = target == "library" ? await game.StoreBlueprintAsync(blueprint, ct) : await game.GiveBlueprintAsync(blueprint, player, ct);
        // Ein aelterer Mod kennt die Funktion nicht; dann kommt eine Lua-Fehlermeldung zurueck.
        if(!answer.StartsWith('{')) return Results.Json(new { result = "rejected", reason = "mod_too_old" });
        return Results.Content(answer, "application/json");
    } catch(Exception ex) when(ex is RconException or IOException or System.Net.Sockets.SocketException) {
        app.Logger.LogWarning(ex, "Sending a blueprint to the game failed");
        return Results.Json(new { result = "rejected", reason = "game_offline" });
    } catch(ArgumentException) {
        return Results.BadRequest("invalid player name");
    }
}

// Gemerkte Blueprints: gemeldete Faelle und der ganze Block zu einem Teilausbau.
app.MapGet("/api/supply-chain/blueprint/saved", async (string? kind, SavedBlueprints saved) => Results.Json(await saved.ListAsync(kind)));

app.MapGet("/api/supply-chain/blueprint/saved/{id:int}", async (int id, SavedBlueprints saved) =>
    await saved.GetAsync(id) is SavedBlueprintDetails found ? Results.Json(found) : Results.NotFound());

app.MapPost("/api/supply-chain/blueprint/saved", async (HttpRequest req, SupplyChainService sc, SavedBlueprints saved, CancellationToken ct) => {
    BlueprintRequest? body = await req.ReadFromJsonAsync<BlueprintRequest>();
    if(body == null || string.IsNullOrWhiteSpace(body.Recipe) || body.Kind is not (SavedBlueprints.Report or SavedBlueprints.Expansion) || body.Note?.Length > 2000) {
        return Results.BadRequest("recipe and kind (report | expansion) required, note up to 2000 characters");
    }
    string surface = body.Surface ?? "nauvis";
    StationBlockOptions options = body.Options;
    StationBlockPlan? plan = await sc.BlueprintAsync(surface, body.Recipe, body.Item, options, true, ct);
    if(plan == null) return Results.NotFound();
    if(body.Kind == SavedBlueprints.Expansion) {
        return plan.Starter == null ? Results.BadRequest("this block has no smaller first stage") : Results.Json(new { id = await saved.AddExpansionAsync(surface, plan) });
    }
    HashSet<string> wares = plan.Stations.Select(s => s.Key).ToHashSet();
    options.Remembered = (await sc.GetChoicesAsync(surface)).Where(c => wares.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value);
    return Results.Json(new { id = await saved.AddReportAsync(surface, plan, body, options, body.Initial, body.Note?.Trim() ?? "") });
});

app.MapDelete("/api/supply-chain/blueprint/saved/{id:int}", async (int id, SavedBlueprints saved) =>
    await saved.DeleteAsync(id) ? Results.Ok() : Results.NotFound());

app.MapPost("/api/supply-chain/blueprint/saved/{id:int}/send", async (int id, HttpRequest req, SavedBlueprints saved, IGameControl game, CancellationToken ct) => {
    BlueprintRequest? body = await req.ReadFromJsonAsync<BlueprintRequest>();
    if(body?.Target is not ("hand" or "library")) return Results.BadRequest("target (hand | library) required");
    SavedBlueprintDetails? found = await saved.GetAsync(id);
    return found?.Blueprint == null ? Results.NotFound() : await sendToGame(found.Blueprint, body.Target, body.Player, game, ct);
});

// Eine Meldung noch einmal rechnen, um zu sehen, ob der Generator sie inzwischen besser loest.
app.MapPost("/api/supply-chain/blueprint/saved/{id:int}/replan", async (int id, SavedBlueprints saved, SupplyChainService sc, CancellationToken ct) => {
    SavedBlueprintDetails? found = await saved.GetAsync(id);
    if(found?.Details is not System.Text.Json.JsonElement details) return Results.NotFound();
    StationBlockOptions options = System.Text.Json.JsonSerializer.Deserialize<StationBlockOptions>(details.GetProperty("options"), SavedBlueprints.Web)!;
    StationBlockPlan? plan = await sc.ReplanAsync(found.Surface, found.Recipe, found.Item, options, ct);
    return plan == null ? Results.NotFound() : Results.Json(plan);
});

// Der Block aus der Vorschau, aufgebaut und gemessen in einer eigenen Factorio-Instanz.
app.MapGet("/api/supply-chain/blueprint/test", (BlockTestService test) =>
    Results.Json(new { unavailable = test.Unavailable, status = test.Status }));

app.MapPost("/api/supply-chain/blueprint/test", async (HttpRequest req, SupplyChainService sc, BlockTestService test, CancellationToken ct) => {
    BlueprintRequest? body = await req.ReadFromJsonAsync<BlueprintRequest>();
    if(body == null || string.IsNullOrWhiteSpace(body.Recipe)) return Results.BadRequest("recipe required");
    if(body.ChainFrom != null) return Results.BadRequest("a chain cannot be tested yet");
    if(test.Unavailable != null) return Results.Json(new { unavailable = test.Unavailable, status = test.Status });
    StationBlockPlan? plan = await sc.BlueprintAsync(body.Surface ?? "nauvis", body.Recipe, body.Item, body.Options, true, ct);
    if(plan == null) return Results.NotFound();
    if(body.Stage == "starter") plan = plan.Starter ?? plan;
    if(plan.Blueprint == null || plan.Production is not { Ok: true }) return Results.BadRequest("only a block with machines can be tested");
    bool started = test.TryStart(plan, sc.ResearchedTechnologies);
    return Results.Json(new { busy = !started, status = test.Status });
});

app.MapDelete("/api/supply-chain/blueprint/test", async (BlockTestService test) => {
    await test.CancelAsync();
    return Results.Json(new { status = test.Status });
});

app.MapGet("/api/supply-chain/locomotive-fuel", async (string? surface, SupplyChainService sc) =>
    Results.Json(await sc.GetLocomotiveFuelOptionsAsync(surface ?? "nauvis")));

app.MapPut("/api/supply-chain/locomotive-fuel", async (HttpRequest req, SupplyChainService sc) => {
    LocomotiveFuel? body = await req.ReadFromJsonAsync<LocomotiveFuel>();
    if(body == null || body.Count < 0 || body.Count > 10000) return Results.BadRequest("count between 0 and 10000 required");
    await sc.SetLocomotiveFuelAsync(body with { Item = string.IsNullOrWhiteSpace(body.Item) ? null : body.Item });
    return Results.Ok();
});

// Was bei einer Ware im Blueprint-Fenster gewaehlt wurde, gilt beim naechsten Blueprint wieder.
app.MapPut("/api/supply-chain/blueprint-choices", async (HttpRequest req, SupplyChainService sc) => {
    RememberChoiceRequest? body = await req.ReadFromJsonAsync<RememberChoiceRequest>();
    if(body?.Choice == null || !(body.Ware.StartsWith(BlockStation.Request + ":", StringComparison.Ordinal) || body.Ware.StartsWith(BlockStation.Deliver + ":", StringComparison.Ordinal))) {
        return Results.BadRequest("ware (request:<item> | deliver:<item>) and choice required");
    }
    await sc.RememberChoiceAsync(body.Surface ?? "nauvis", body.Ware, body.Choice);
    return Results.Ok();
});

app.MapPut("/api/supply-chain/flags", async (HttpRequest req, SupplyChainService sc) => {
    SetFlagRequest? body = await req.ReadFromJsonAsync<SetFlagRequest>();
    if(body == null || string.IsNullOrWhiteSpace(body.Item) || !SupplyChainService.IsKnownFlag(body.Flag)) {
        return Results.BadRequest("item and a known flag required");
    }
    await sc.SetFlagAsync(body.Surface ?? "nauvis", body.Item, body.Flag, body.On);
    return Results.Ok();
});

app.MapDelete("/api/supply-chain/{id:int}", async (int id, SupplyChainService sc) => {
    bool ok = await sc.DeleteAsync(id);
    return ok ? Results.Ok() : Results.NotFound();
});

app.MapGet("/api/supply-chain/train-availability", (string? surface, SupplyChainService sc) => {
    return Results.Json(sc.GetTrainAvailability(surface ?? "nauvis"));
});

app.MapGet("/api/supply-chain/recipes/{item}", (string item, string? surface, SupplyChainService sc) => {
    return Results.Json(sc.GetRecipesForItem(item, surface ?? "nauvis"));
});

app.Run();

namespace Fdash.Api {

internal sealed record BlueprintRequest {
    public string Recipe { get; init; } = "";
    public string? Item { get; init; }
    public string? Surface { get; init; }
    public bool Trains { get; init; } = true;
    public Dictionary<string, bool>? Include { get; init; }
    public Dictionary<string, string>? Names { get; init; }
    /// <summary>Stationsschluessel -&gt; Zuege je Haltestelle.</summary>
    public Dictionary<string, int>? TrainCounts { get; init; }
    /// <summary>0 oder ohne Angabe = nur Stationen.</summary>
    public int Machines { get; init; }
    /// <summary>So viele Maschinen, wie hineinpassen; <see cref="Machines"/> gilt dann nicht.</summary>
    public bool Most { get; init; }
    /// <summary>Fuers Erste nur so viele davon setzen, 0 = alle.</summary>
    public int Initial { get; init; }
    /// <summary>Nur Stationen, passend fuer <see cref="Machines"/> Maschinen.</summary>
    public bool StationsOnly { get; init; }
    /// <summary>Beim Senden und Testen: starter | expansion, ohne Angabe der ganze Block.</summary>
    public string? Stage { get; init; }
    /// <summary>Nur beim Merken: report | expansion.</summary>
    public string? Kind { get; init; }
    public string? Note { get; init; }
    /// <summary>Groesse des Blocks in Zellen.</summary>
    public int CellsWide { get; init; } = 1;
    public int CellsHigh { get; init; } = 1;
    public string? Building { get; init; }
    /// <summary>Die ganze Kette ab diesem Rohstoff, dazu wie viel sie liefern soll.</summary>
    public string? ChainFrom { get; init; }
    public double ChainPerMin { get; init; }
    public Dictionary<string, string>? Byproducts { get; init; }
    /// <summary>Zutat -&gt; station | make | open.</summary>
    public Dictionary<string, string>? Sources { get; init; }
    /// <summary>Nur beim Senden: hand | library.</summary>
    public string? Target { get; init; }
    public string? Player { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public StationBlockOptions Options => new StationBlockOptions {
        Trains = Trains,
        Include = Include ?? new Dictionary<string, bool>(),
        Names = Names ?? new Dictionary<string, string>(),
        TrainCounts = TrainCounts ?? new Dictionary<string, int>(),
        Machines = Math.Max(0, Machines),
        Most = Most,
        Initial = Math.Max(0, Initial),
        StationsOnly = StationsOnly,
        CellsWide = CellsWide,
        CellsHigh = CellsHigh,
        Building = Building,
        ChainFrom = ChainFrom,
        ChainPerMin = ChainPerMin,
        Byproducts = Byproducts ?? new Dictionary<string, string>(),
        Sources = Sources ?? new Dictionary<string, string>()
    };
}

internal sealed record StartResearchRequest {
    public string Tech { get; init; } = "";
}

internal sealed record CreateChainRequest {
    public string TargetItem { get; init; } = "";
    public string? RecipeName { get; init; }
    public string? Surface { get; init; }
    public double? TargetPerMin { get; init; }
}

internal sealed record UpdateChainRequest {
    public string? Name { get; init; }
    public string? TargetItem { get; init; }
    public string? RecipeName { get; init; }
    public double? TargetPerMin { get; init; }
}

internal sealed record ReplaceNodesRequest {
    public List<SupplyNode>? Nodes { get; init; }
}

internal sealed record RememberChoiceRequest {
    public string? Surface { get; init; }
    public string Ware { get; init; } = "";
    public WareChoice? Choice { get; init; }
}

internal sealed record SetFlagRequest {
    public string? Surface { get; init; }
    public string Item { get; init; } = "";
    public string Flag { get; init; } = "";
    public bool On { get; init; }
}

}

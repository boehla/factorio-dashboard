using System.Globalization;
using System.Text.Json;
using Fdash.Analysis;
using Fdash.Analysis.Blueprints;
using Fdash.Collector;
using Fdash.Core;
using Fdash.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Fdash.Api;

public sealed class SupplyChainDto {
    public int Id { get; set; }
    public string TargetItem { get; set; } = "";
    public string RecipeName { get; set; } = "";
    public string? Name { get; set; }
    public string Surface { get; set; } = "nauvis";
    public double? TargetPerMin { get; set; }
    public List<SupplyNode> Nodes { get; set; } = new();
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

public sealed class TrainAvailabilityDto {
    public Dictionary<string, TrainItemInfo> Provides { get; set; } = new();
    public Dictionary<string, TrainItemInfo> Requests { get; set; } = new();
}

public sealed class TrainItemInfo {
    public string ItemType { get; set; } = "item";
    public int StationCount { get; set; } = 1;
}

public sealed class RecipeOptionDto {
    public string Name { get; set; } = "";
    public double Energy { get; set; }
    public string? Category { get; set; }
    public bool AllowProductivity { get; set; }
    /// <summary>Das uebliche Rezept des Items, siehe <see cref="RecipeIndex.StandardOf"/>.</summary>
    public bool Standard { get; set; }
    /// <summary>Recycling, Entsorgung, Fass leeren: nur auf Wunsch anzeigen.</summary>
    public bool Disposal { get; set; }
    /// <summary>Das Item faellt hier nur nebenbei an.</summary>
    public bool Byproduct { get; set; }
    /// <summary>available | researchable | out_of_reach | locked</summary>
    public string Tier { get; set; } = "";
    /// <summary>Fehlende Technologien in Forschungsreihenfolge.</summary>
    public List<string> Techs { get; set; } = new();
    public int MachineCount { get; set; }
    public List<RecipeIoDto> Ingredients { get; set; } = new();
    public List<RecipeIoDto> Products { get; set; } = new();
}

public sealed class RecipeIoDto {
    public string Name { get; set; } = "";
    public string Type { get; set; } = "item";
    public double Amount { get; set; }
}

/// <summary>Brennstoff, mit dem neue Loks losfahren; gilt fuer alle Blueprints.</summary>
public sealed class LocomotiveFuelDto {
    /// <summary>Null = womit die Zuege der jeweiligen Ware schon fahren.</summary>
    public string? Item { get; set; }
    public int Count { get; set; }
    /// <summary>Womit die meisten Zuege fahren.</summary>
    public string? Usual { get; set; }
    public List<FuelChoiceDto> Choices { get; set; } = new();
}

public sealed class FuelChoiceDto {
    public string Name { get; set; } = "";
    public int Trains { get; set; }
    /// <summary>So viel passt in eine Lok.</summary>
    public int Max { get; set; }
}

public sealed class SupplyChainService : IHostedService {
    /// <summary>Haelt ein Item dauerhaft fuer vorhanden, ohne Zugstation.</summary>
    public const string FlagOnSite = "onsite";
    /// <summary>Aus der Bauliste in den zugeklappten Abschnitt "Spaeter" verschoben.</summary>
    public const string FlagLater = "later";
    /// <summary>On-site-Vorschlag abgelehnt, nicht erneut anbieten.</summary>
    public const string FlagDismissed = "dismissed";

    private readonly string connStr;
    private readonly PrototypeExporter proto;
    private readonly ISnapshotBus bus;
    private readonly SnapshotView view;
    private readonly TechLedger ledger;

    // Der Index ueber knapp 13.000 Rezepte wird nur neu gebaut, wenn der
    // Prototyp-Export neu geladen wurde (dann ist Recipes ein anderes Objekt).
    private RecipeIndex? index;

    // In-memory train cache, refreshed on every stations snapshot
    private readonly Dictionary<string, TrainAvailabilityDto> trainCache = new();
    // Ein Block mit Maschinen rechnet bis zu einigen Sekunden auf mehreren Kernen; immer nur einer.
    private readonly SemaphoreSlim blueprintGate = new SemaphoreSlim(1);
    private readonly List<(string Key, StationBlockPlan Plan, int Initial)> recentBlueprints = new List<(string, StationBlockPlan, int)>();

    public SupplyChainService(IOptions<StorageOptions> storageOpts, PrototypeExporter proto, ISnapshotBus bus,
            SnapshotView view, TechLedger ledger) {
        connStr = new SqliteConnectionStringBuilder {
            DataSource = storageOpts.Value.DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        this.proto = proto;
        this.bus = bus;
        this.view = view;
        this.ledger = ledger;
    }

    public async Task StartAsync(CancellationToken ct) {
        await InitializeAsync();
        bus.OnSnapshot += OnBusSnapshot;
    }

    public Task StopAsync(CancellationToken ct) {
        bus.OnSnapshot -= OnBusSnapshot;
        return Task.CompletedTask;
    }

    private async Task OnBusSnapshot(Snapshot s) {
        if (s.Job.StartsWith("stations@")) {
            string surface = s.Job[(s.Job.IndexOf('@') + 1)..];
            try { RefreshTrainCache(surface, s.Payload); } catch { }
        }
        await Task.CompletedTask;
    }

    public async Task InitializeAsync() {
        using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS supply_chains (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                target_item     TEXT NOT NULL,
                recipe_name     TEXT NOT NULL,
                name            TEXT,
                surface         TEXT NOT NULL DEFAULT 'nauvis',
                target_per_min  REAL,
                created_at      TEXT NOT NULL DEFAULT (datetime('now')),
                updated_at      TEXT NOT NULL DEFAULT (datetime('now'))
            );
            CREATE TABLE IF NOT EXISTS supply_chain_nodes (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                chain_id        INTEGER NOT NULL REFERENCES supply_chains(id) ON DELETE CASCADE,
                parent_node_id  INTEGER REFERENCES supply_chain_nodes(id) ON DELETE CASCADE,
                item_name       TEXT NOT NULL,
                item_type       TEXT NOT NULL DEFAULT 'item',
                amount_per_craft REAL NOT NULL,
                source          TEXT NOT NULL DEFAULT 'local',
                child_recipe    TEXT,
                sort_order      INTEGER NOT NULL DEFAULT 0,
                created_at      TEXT NOT NULL DEFAULT (datetime('now'))
            );
            CREATE INDEX IF NOT EXISTS idx_sc_nodes_chain ON supply_chain_nodes(chain_id);
            CREATE INDEX IF NOT EXISTS idx_sc_nodes_parent ON supply_chain_nodes(parent_node_id);
            CREATE TABLE IF NOT EXISTS supply_item_flags (
                surface         TEXT NOT NULL,
                item_name       TEXT NOT NULL,
                flag            TEXT NOT NULL,
                PRIMARY KEY (surface, item_name, flag)
            );
            CREATE TABLE IF NOT EXISTS planner_settings (
                key             TEXT PRIMARY KEY,
                value           TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS blueprint_choices (
                surface         TEXT NOT NULL,
                ware            TEXT NOT NULL,
                kind            TEXT NOT NULL,
                value           TEXT NOT NULL,
                PRIMARY KEY (surface, ware, kind)
            );
            PRAGMA journal_mode=WAL;
            PRAGMA foreign_keys=ON;";
        await cmd.ExecuteNonQueryAsync();

        // Spalte kam spaeter dazu; bestehende Knoten hat der Benutzer selbst
        // gewaehlt, sie duerfen beim Zerlegen also nicht ueberschrieben werden.
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('supply_chain_nodes') WHERE name = 'origin'";
        if((long)(await cmd.ExecuteScalarAsync())! == 0) {
            cmd.CommandText = "ALTER TABLE supply_chain_nodes ADD COLUMN origin TEXT NOT NULL DEFAULT 'manual'";
            await cmd.ExecuteNonQueryAsync();
        }
    }

    // ---- Train cache ----

    public TrainAvailabilityDto GetTrainAvailability(string surface) {
        if (trainCache.TryGetValue(surface, out var a)) return a;
        return new TrainAvailabilityDto();
    }

    public void RefreshTrainCache(string surface, JsonElement stationsPayload) {
        var provides = new Dictionary<string, TrainItemInfo>(StringComparer.Ordinal);
        var requests = new Dictionary<string, TrainItemInfo>(StringComparer.Ordinal);

        if (stationsPayload.TryGetProperty("stations", out JsonElement stations)
            && stations.ValueKind == JsonValueKind.Object) {
            foreach (JsonProperty st in stations.EnumerateObject()) {
                var label = StationNames.Parse(st.Name);
                if (label.Item == null || !label.HasRole) continue;
                int cnt = 0;
                try { cnt = st.Value.GetProperty("stops").GetInt32(); } catch { }
                var info = new TrainItemInfo { ItemType = label.Type, StationCount = cnt };
                if (label.Provides) provides.TryAdd(label.Item, info);
                if (label.Requests) requests.TryAdd(label.Item, info);
            }
        }

        trainCache[surface] = new TrainAvailabilityDto { Provides = provides, Requests = requests };
    }

    // ---- Chains CRUD ----

    public async Task<List<SupplyChainDto>> ListAsync() {
        using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, target_item, recipe_name, name, surface, target_per_min, created_at, updated_at FROM supply_chains ORDER BY updated_at DESC";
        var list = new List<SupplyChainDto>();
        using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) {
            list.Add(new SupplyChainDto {
                Id = r.GetInt32(0),
                TargetItem = r.GetString(1),
                RecipeName = r.GetString(2),
                Name = r.IsDBNull(3) ? null : r.GetString(3),
                Surface = r.GetString(4),
                TargetPerMin = r.IsDBNull(5) ? null : r.GetDouble(5),
                CreatedAt = r.GetString(6),
                UpdatedAt = r.GetString(7)
            });
        }
        return list;
    }

    public async Task<SupplyChainDto?> GetAsync(int id) {
        using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, target_item, recipe_name, name, surface, target_per_min, created_at, updated_at FROM supply_chains WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        var chain = new SupplyChainDto {
            Id = r.GetInt32(0),
            TargetItem = r.GetString(1),
            RecipeName = r.GetString(2),
            Name = r.IsDBNull(3) ? null : r.GetString(3),
            Surface = r.GetString(4),
            TargetPerMin = r.IsDBNull(5) ? null : r.GetDouble(5),
            CreatedAt = r.GetString(6),
            UpdatedAt = r.GetString(7)
        };
        r.Close();

        var flat = await LoadNodesFlatAsync(conn, id);
        chain.Nodes = BuildTreeFromFlat(flat);
        return chain;
    }

    public async Task<SupplyChainDto> CreateAsync(string targetItem, string recipeName, string surface, double? targetPerMin) {
        using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"INSERT INTO supply_chains (target_item, recipe_name, surface, target_per_min, created_at, updated_at)
            VALUES ($t, $r, $s, $p, datetime('now'), datetime('now'));
            SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$t", targetItem);
        cmd.Parameters.AddWithValue("$r", recipeName);
        cmd.Parameters.AddWithValue("$s", surface);
        cmd.Parameters.AddWithValue("$p", targetPerMin != null ? targetPerMin.Value : DBNull.Value);
        long id = (long)(await cmd.ExecuteScalarAsync())!;
        return new SupplyChainDto {
            Id = (int)id,
            TargetItem = targetItem,
            RecipeName = recipeName,
            Surface = surface,
            TargetPerMin = targetPerMin,
            CreatedAt = DateTime.UtcNow.ToString("o"),
            UpdatedAt = DateTime.UtcNow.ToString("o")
        };
    }

    public async Task<bool> UpdateAsync(int id, string? name, string? targetItem, string? recipeName, double? targetPerMin) {
        using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync();
        // Build dynamic SET
        var sets = new List<string> { "updated_at = datetime('now')" };
        var parms = new List<SqliteParameter>();
        parms.Add(new SqliteParameter("$id", id));

        if (name != null) { sets.Add("name = $n"); parms.Add(new SqliteParameter("$n", name)); }
        if (targetItem != null) { sets.Add("target_item = $ti"); parms.Add(new SqliteParameter("$ti", targetItem)); }
        if (recipeName != null) { sets.Add("recipe_name = $r"); parms.Add(new SqliteParameter("$r", recipeName)); }
        // 0 heisst "keine Zielrate mehr": null kommt im Request auch dann an, wenn
        // das Feld gar nicht gemeint war.
        if (targetPerMin != null) {
            sets.Add("target_per_min = $p");
            parms.Add(new SqliteParameter("$p", targetPerMin.Value > 0 ? targetPerMin.Value : DBNull.Value));
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"UPDATE supply_chains SET {string.Join(", ", sets)} WHERE id = $id";
        cmd.Parameters.AddRange(parms.ToArray());
        int rows = await cmd.ExecuteNonQueryAsync();
        return rows > 0;
    }

    public async Task<bool> DeleteAsync(int id) {
        using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM supply_chain_nodes WHERE chain_id = $id; DELETE FROM supply_chains WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        int rows = await cmd.ExecuteNonQueryAsync();
        return rows > 0;
    }

    public async Task<bool> ReplaceNodesAsync(int chainId, List<SupplyNode> nodes) {
        using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync();
        using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM supply_chain_nodes WHERE chain_id = $cid";
        cmd.Parameters.AddWithValue("$cid", chainId);
        await cmd.ExecuteNonQueryAsync();

        await InsertNodesAsync(conn, chainId, null, nodes);

        cmd.CommandText = "UPDATE supply_chains SET updated_at = datetime('now') WHERE id = $cid";
        await cmd.ExecuteNonQueryAsync();

        await tx.CommitAsync();
        return true;
    }

    // ---- Item flags (on-site, later) ----

    public static bool IsKnownFlag(string flag) =>
        flag == FlagOnSite || flag == FlagLater || flag == FlagDismissed;

    public async Task SetFlagAsync(string surface, string item, string flag, bool on) {
        using(SqliteConnection conn = new SqliteConnection(connStr)) {
            await conn.OpenAsync();
            using(SqliteCommand cmd = conn.CreateCommand()) {
                cmd.CommandText = on
                    ? "INSERT OR IGNORE INTO supply_item_flags (surface, item_name, flag) VALUES ($s, $i, $f)"
                    : "DELETE FROM supply_item_flags WHERE surface = $s AND item_name = $i AND flag = $f";
                cmd.Parameters.AddWithValue("$s", surface);
                cmd.Parameters.AddWithValue("$i", item);
                cmd.Parameters.AddWithValue("$f", flag);
                await cmd.ExecuteNonQueryAsync();
                if(flag != FlagOnSite) return;
                // Die Markierung sagt auch, woher die Ware kommt, und sie ist neuer als die gemerkte Auswahl.
                cmd.CommandText = "DELETE FROM blueprint_choices WHERE surface = $s AND ware = $w AND kind IN ($include, $source)";
                cmd.Parameters.AddWithValue("$w", $"{BlockStation.Request}:{item}");
                cmd.Parameters.AddWithValue("$include", choiceInclude);
                cmd.Parameters.AddWithValue("$source", choiceSource);
                await cmd.ExecuteNonQueryAsync();
            }
        }
    }

    private async Task<Dictionary<string, HashSet<string>>> loadFlagsAsync(string surface) {
        Dictionary<string, HashSet<string>> flags = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal) {
            [FlagOnSite] = new HashSet<string>(StringComparer.Ordinal),
            [FlagLater] = new HashSet<string>(StringComparer.Ordinal),
            [FlagDismissed] = new HashSet<string>(StringComparer.Ordinal)
        };
        using(SqliteConnection conn = new SqliteConnection(connStr)) {
            await conn.OpenAsync();
            using(SqliteCommand cmd = conn.CreateCommand()) {
                cmd.CommandText = "SELECT item_name, flag FROM supply_item_flags WHERE surface = $s";
                cmd.Parameters.AddWithValue("$s", surface);
                using(SqliteDataReader r = await cmd.ExecuteReaderAsync()) {
                    while(await r.ReadAsync()) {
                        if(flags.TryGetValue(r.GetString(1), out HashSet<string>? set)) set.Add(r.GetString(0));
                    }
                }
            }
        }
        return flags;
    }

    // ---- Letzte Auswahl je Ware im Blueprint-Fenster ----

    private const string choiceInclude = "include";
    private const string choiceStation = "station";
    private const string choiceSource = "source";
    private const string choiceByproduct = "byproduct";
    private const string choiceTrains = "trains";

    /// <param name="ware">Wie <see cref="BlockStation.Key"/>.</param>
    /// <param name="choice">Was null ist, bleibt, wie es gespeichert war.</param>
    public async Task RememberChoiceAsync(string surface, string ware, WareChoice choice) {
        (string Kind, string? Value)[] values = {
            (choiceInclude, choice.Include?.ToString()), (choiceStation, choice.Station), (choiceSource, choice.Source), (choiceByproduct, choice.Byproduct),
            (choiceTrains, choice.Trains?.ToString(CultureInfo.InvariantCulture))
        };
        using(SqliteConnection conn = new SqliteConnection(connStr)) {
            await conn.OpenAsync();
            foreach((string kind, string? value) in values) {
                if(value == null) continue;
                using(SqliteCommand cmd = conn.CreateCommand()) {
                    cmd.CommandText = @"INSERT INTO blueprint_choices (surface, ware, kind, value) VALUES ($s, $w, $k, $v)
                        ON CONFLICT(surface, ware, kind) DO UPDATE SET value = excluded.value";
                    cmd.Parameters.AddWithValue("$s", surface);
                    cmd.Parameters.AddWithValue("$w", ware);
                    cmd.Parameters.AddWithValue("$k", kind);
                    cmd.Parameters.AddWithValue("$v", value);
                    await cmd.ExecuteNonQueryAsync();
                }
            }
        }
    }

    public async Task<Dictionary<string, WareChoice>> GetChoicesAsync(string surface) {
        Dictionary<string, WareChoice> choices = new Dictionary<string, WareChoice>(StringComparer.Ordinal);
        using(SqliteConnection conn = new SqliteConnection(connStr)) {
            await conn.OpenAsync();
            using(SqliteCommand cmd = conn.CreateCommand()) {
                cmd.CommandText = "SELECT ware, kind, value FROM blueprint_choices WHERE surface = $s";
                cmd.Parameters.AddWithValue("$s", surface);
                using(SqliteDataReader r = await cmd.ExecuteReaderAsync()) {
                    while(await r.ReadAsync()) {
                        string ware = r.GetString(0), value = r.GetString(2);
                        WareChoice known = choices.GetValueOrDefault(ware) ?? new WareChoice();
                        switch(r.GetString(1)) {
                            case choiceInclude: choices[ware] = known with { Include = value == bool.TrueString }; break;
                            case choiceStation: choices[ware] = known with { Station = value }; break;
                            case choiceSource: choices[ware] = known with { Source = value }; break;
                            case choiceByproduct: choices[ware] = known with { Byproduct = value }; break;
                            case choiceTrains: choices[ware] = known with { Trains = int.TryParse(value, out int trains) ? trains : null }; break;
                        }
                    }
                }
            }
        }
        return choices;
    }

    // ---- Einstellungen fuer alle Blueprints ----

    private const string fuelSetting = "locomotive_fuel";
    private static readonly JsonSerializerOptions camelCase = new JsonSerializerOptions(JsonSerializerDefaults.Web);

    public async Task<LocomotiveFuel> GetLocomotiveFuelAsync() {
        using(SqliteConnection conn = new SqliteConnection(connStr)) {
            await conn.OpenAsync();
            using(SqliteCommand cmd = conn.CreateCommand()) {
                cmd.CommandText = "SELECT value FROM planner_settings WHERE key = $k";
                cmd.Parameters.AddWithValue("$k", fuelSetting);
                LocomotiveFuel? saved = await cmd.ExecuteScalarAsync() is string value ? JsonSerializer.Deserialize<LocomotiveFuel>(value, camelCase) : null;
                return saved ?? new LocomotiveFuel(null, LocomotiveFuel.Standard);
            }
        }
    }

    public async Task SetLocomotiveFuelAsync(LocomotiveFuel fuel) {
        using(SqliteConnection conn = new SqliteConnection(connStr)) {
            await conn.OpenAsync();
            using(SqliteCommand cmd = conn.CreateCommand()) {
                cmd.CommandText = "INSERT INTO planner_settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
                cmd.Parameters.AddWithValue("$k", fuelSetting);
                cmd.Parameters.AddWithValue("$v", JsonSerializer.Serialize(fuel, camelCase));
                await cmd.ExecuteNonQueryAsync();
            }
        }
    }

    /// <summary>Was zur Wahl steht: womit Zuege schon fahren und was sich sonst schon herstellen laesst.</summary>
    public async Task<LocomotiveFuelDto> GetLocomotiveFuelOptionsAsync(string surface) {
        LocomotiveFuel fuel = await GetLocomotiveFuelAsync();
        TrainGroupIndex groups = new TrainGroupIndex(view.Get("train_groups")?.Data ?? default);
        ProductionCatalog catalog = productionCatalog(surface);
        const string locomotive = "locomotive";
        List<string> names = proto.Items.Values
            .Where(i => i.FuelValue > 0 && proto.Logistics.ContainsKey(locomotive) && catalog.Burns(locomotive, i.Name) && catalog.CanBuild(i.Name))
            .Select(i => i.Name).Concat(groups.FuelUse.Keys).Distinct().ToList();
        if(fuel.Item != null && !names.Contains(fuel.Item)) names.Add(fuel.Item);
        return new LocomotiveFuelDto {
            Item = fuel.Item, Count = fuel.Count, Usual = groups.CommonFuel,
            Choices = names.OrderByDescending(n => groups.FuelUse.GetValueOrDefault(n)).ThenBy(n => n, StringComparer.Ordinal).Select(n => new FuelChoiceDto {
                Name = n, Trains = groups.FuelUse.GetValueOrDefault(n), Max = catalog.FuelStacks(locomotive, n, int.MaxValue).Sum()
            }).ToList()
        };
    }

    // ---- Planner ----

    /// <summary>Chain mit Live-Zustand an jedem Knoten.</summary>
    public async Task<SupplyChainDto?> GetAnnotatedAsync(int id) {
        SupplyChainDto? chain = await GetAsync(id);
        if(chain == null || !proto.Loaded) return chain;
        SupplyPlanner planner = new SupplyPlanner(await loadWorldAsync(chain.Surface));
        planner.Annotate(toPlan(chain));
        return chain;
    }

    /// <summary>
    /// Welche Spieldaten noch fehlen. Nach einem Mod-Update faengt der Mod von
    /// vorn an zu zaehlen, und der Erzfeld-Scan braucht auf einer grossen Karte
    /// Minuten. Wer in der Zeit zerlegt, bekaeme Umwegrezepte fuer Erze.
    /// </summary>
    public List<string> MissingData(string surface) {
        List<string> missing = new List<string>();
        foreach(string job in new[] { "stations", "assemblers", "resources" }) {
            if(surfaceData(job, surface).ValueKind == JsonValueKind.Undefined) missing.Add(job);
        }
        return missing;
    }

    // Ohne den Rueckfall von SnapshotView auf den Job ohne Oberflaeche: dort steht
    // der zuletzt gemeldete Planet, und dessen Maschinen haben hier nichts verloren.
    private JsonElement surfaceData(string job, string surface) =>
        bus.Latest(job + "@" + surface) == null ? default : view.Get(job, surface)!.Data;

    /// <summary>Fuellt den Baum bis zu vorhandenen Items auf und speichert ihn.</summary>
    public async Task<BreakdownResult?> BreakdownAsync(int id) {
        SupplyChainDto? chain = await GetAsync(id);
        if(chain == null || !proto.Loaded) return null;
        SupplyPlanner planner = new SupplyPlanner(await loadWorldAsync(chain.Surface));
        BreakdownResult result = planner.Breakdown(toPlan(chain));
        await ReplaceNodesAsync(id, chain.Nodes);
        if(result.RecipeName != chain.RecipeName) await UpdateAsync(id, null, null, result.RecipeName, null);
        return result;
    }

    /// <summary>Bauliste ueber die genannten Chains, ohne Angabe ueber alle der Oberflaeche.</summary>
    public async Task<BuildListResult?> BuildListAsync(string surface, IReadOnlySet<int>? only) {
        if(!proto.Loaded) return null;
        List<SupplyPlanChain> chains = new List<SupplyPlanChain>();
        foreach(SupplyChainDto c in await ListAsync()) {
            if(c.Surface != surface || (only != null && !only.Contains(c.Id))) continue;
            SupplyChainDto? full = await GetAsync(c.Id);
            if(full != null) chains.Add(toPlan(full));
        }
        BuildListResult result = new SupplyPlanner(await loadWorldAsync(surface)).BuildList(chains);
        result.MissingData = MissingData(surface);
        return result;
    }

    /// <summary>Stations-Blueprint fuer ein Rezept, null wenn es das Rezept nicht gibt.</summary>
    /// <param name="item">Das Item, um das es geht; bei mehreren Produkten steht es oben.</param>
    /// <param name="asShown">Genau den Block, den die Vorschau zu dieser Anfrage zuletzt gezeigt hat.</param>
    public async Task<StationBlockPlan?> BlueprintAsync(string surface, string recipe, string? item, StationBlockOptions options,
            bool asShown, CancellationToken cancel) {
        if(!proto.Loaded || !proto.Recipes.TryGetValue(recipe, out RecipeProto? r)) return null;
        // Der Teilausbau gehoert nicht zum Schluessel: Er entsteht aus demselben Block, ohne neu zu rechnen.
        options.Fuel = await GetLocomotiveFuelAsync();
        string key = JsonSerializer.Serialize(new { surface, recipe, item, options });
        await blueprintGate.WaitAsync(cancel);
        try {
            (string Key, StationBlockPlan Plan, int Initial) known = recentBlueprints.LastOrDefault(b => b.Key == key);
            // Aendert sich nur der Teilausbau, soll der grosse Block derselbe bleiben; sonst passten sie nicht zusammen.
            if(known.Plan != null && (asShown || known.Initial != options.Initial)) {
                remember(key, known.Plan, options.Initial);
                return known.Plan.WithStarter(options.Initial);
            }
            StationBlockPlan plan = await planBlueprintAsync(surface, r, item, options, cancel);
            remember(key, plan, options.Initial);
            return plan;
        } finally {
            blueprintGate.Release();
        }
    }

    private void remember(string key, StationBlockPlan plan, int initial) {
        recentBlueprints.RemoveAll(b => b.Key == key);
        recentBlueprints.Add((key, plan, initial));
        if(recentBlueprints.Count > 20) recentBlueprints.RemoveAt(0);
    }

    /// <summary>Rechnet eine Meldung noch einmal, mit der Auswahl von damals und dem Spielstand von jetzt.</summary>
    public async Task<StationBlockPlan?> ReplanAsync(string surface, string recipe, string? item, StationBlockOptions options, CancellationToken cancel) {
        if(!proto.Loaded || !proto.Recipes.TryGetValue(recipe, out RecipeProto? r)) return null;
        await blueprintGate.WaitAsync(cancel);
        try {
            return (await plannerAsync(surface)).Plan(r, item, options, cancel);
        } finally {
            blueprintGate.Release();
        }
    }

    /// <summary>Forschungsstand des Saves, null solange der Mod noch keinen gemeldet hat.</summary>
    public IReadOnlySet<string>? ResearchedTechnologies => ledger.Researched(view.SaveId);

    private async Task<StationBlockPlan> planBlueprintAsync(string surface, RecipeProto recipe, string? item, StationBlockOptions options,
            CancellationToken cancel) {
        options.Remembered = await GetChoicesAsync(surface);
        return (await plannerAsync(surface)).Plan(recipe, item, options, cancel);
    }

    private async Task<StationBlockPlanner> plannerAsync(string surface) {
        Dictionary<string, int> stations = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach(JsonProperty s in Json.Object(surfaceData("stations", surface), "stations")) {
            stations[s.Name] = Json.Int(s.Value, "stops");
        }
        TrainGroupIndex groups = new TrainGroupIndex(view.Get("train_groups")?.Data ?? default);
        Dictionary<string, HashSet<string>> flags = await loadFlagsAsync(surface);
        return new StationBlockPlanner(groups, stations, flags[FlagOnSite], productionCatalog(surface));
    }

    /// <summary>Gebaeude, Belts und Inserter fuer den Blueprint-Generator, dazu was davon schon baubar ist.</summary>
    private ProductionCatalog productionCatalog(string surface) {
        RecipeIndex recipes = recipeIndex();
        RecipeAvailability available = availability(recipes, RecipeQuery.MachinesFrom(surfaceData("assemblers", surface)), surface);
        Dictionary<string, TrainItemInfo> provides = GetTrainAvailability(surface).Provides;
        return new ProductionCatalog {
            Crafters = proto.Crafters, Logistics = proto.Logistics, Modules = proto.Modules, Items = proto.Items, Fluids = proto.Fluids,
            Recipes = proto.Recipes,
            CanBuild = item => recipes.ProducedBy(item).Any(r => !RecipeIndex.IsDisposal(r) && available.TierOf(r) == RecipeTier.Available),
            Unlocked = name => proto.Recipes.TryGetValue(name, out RecipeProto? r) && available.TierOf(r) == RecipeTier.Available,
            Suppliers = item => provides.TryGetValue(item, out TrainItemInfo? info) ? info.StationCount : 0,
            Raws = proto.Resources.Values.Where(r => r.Product != null).Select(r => r.Product!).Distinct().ToList()
        };
    }

    private static SupplyPlanChain toPlan(SupplyChainDto c) => new SupplyPlanChain {
        Id = c.Id, TargetItem = c.TargetItem, RecipeName = c.RecipeName, TargetPerMin = c.TargetPerMin, Nodes = c.Nodes
    };

    /// <summary>Momentaufnahme von Zugnetz, Maschinen, Forschung und Markierungen.</summary>
    private async Task<SupplyWorld> loadWorldAsync(string surface) {
        RecipeIndex recipes = recipeIndex();
        JsonElement assemblers = surfaceData("assemblers", surface);
        JsonElement production = surfaceData("production", surface);
        JsonElement resources = surfaceData("resources", surface);
        Func<string, int> machinesOf = RecipeQuery.MachinesFrom(assemblers);
        TrainAvailabilityDto trains = GetTrainAvailability(surface);
        Dictionary<string, HashSet<string>> flags = await loadFlagsAsync(surface);

        // Nur was auf dieser Oberflaeche wirklich liegt: der Prototyp kennt auch
        // Felder, die es auf der Karte nicht gibt.
        Dictionary<string, int> mineable = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach(JsonProperty r in Json.Object(resources, "resources")) {
            if(!proto.Resources.TryGetValue(r.Name, out ResourceProto? rp) || rp.Product == null) continue;
            int drills = Json.Int(Json.Sub(r.Value, "drills"), "total");
            mineable[rp.Product] = (mineable.TryGetValue(rp.Product, out int n) ? n : 0) + drills;
        }

        return new SupplyWorld {
            Index = recipes,
            Availability = availability(recipes, machinesOf, surface),
            Provides = wares(trains.Provides),
            Requests = wares(trains.Requests),
            OnSite = flags[FlagOnSite],
            Later = flags[FlagLater],
            Dismissed = flags[FlagDismissed],
            MachinesOf = machinesOf,
            State = RecipeQuery.StateFrom(production, assemblers),
            Mineable = mineable,
            BurntFrom = proto.BurntFrom,
            Crafters = proto.Crafters
        };
    }

    private static Dictionary<string, TrainWare> wares(Dictionary<string, TrainItemInfo> items) {
        Dictionary<string, TrainWare> map = new Dictionary<string, TrainWare>(StringComparer.Ordinal);
        foreach(KeyValuePair<string, TrainItemInfo> kv in items) {
            map[kv.Key] = new TrainWare(kv.Value.ItemType, kv.Value.StationCount);
        }
        return map;
    }

    private RecipeIndex recipeIndex() {
        RecipeIndex? current = index;
        if(current == null || !ReferenceEquals(current.Recipes, proto.Recipes)) {
            current = new RecipeIndex(proto.Recipes);
            index = current;
        }
        return current;
    }

    private RecipeAvailability availability(RecipeIndex recipes, Func<string, int> machinesOf, string surface) {
        JobPayload? recipeState = view.Get("recipe_state");
        TechGraph graph = new TechGraph(proto.Technologies, surfaceData("research_state", surface), ledger.Researched(view.SaveId));
        return new RecipeAvailability(recipes, proto.Technologies, proto.UnlockedBy, graph,
            recipeState?.Data ?? default, machinesOf);
    }

    // ---- Recipe info ----

    /// <summary>
    /// Alle Rezepte fuer ein Item, das wahrscheinlichste zuerst: Standard, dann
    /// was schon laeuft, dann nach Erreichbarkeit. Entsorgung steht am Ende.
    /// </summary>
    public List<RecipeOptionDto> GetRecipesForItem(string itemName, string surface) {
        if(!proto.Loaded) return new List<RecipeOptionDto>();
        RecipeIndex recipes = recipeIndex();
        Func<string, int> machinesOf = RecipeQuery.MachinesFrom(surfaceData("assemblers", surface));
        RecipeAvailability available = availability(recipes, machinesOf, surface);
        RecipeProto? standard = recipes.StandardOf(itemName);

        List<(RecipeOptionDto Dto, RecipeTier Tier)> options = new List<(RecipeOptionDto, RecipeTier)>();
        foreach(RecipeProto r in recipes.ProducedBy(itemName)) {
            RecipeTier tier = available.TierOf(r);
            options.Add((new RecipeOptionDto {
                Name = r.Name,
                Energy = r.EnergyRequired,
                Category = r.Category,
                AllowProductivity = r.AllowProductivity,
                Standard = r.Name == standard?.Name,
                Disposal = RecipeIndex.IsDisposal(r) || r.Hidden || RecipeIndex.NetOutput(r, itemName) <= 0,
                Byproduct = !RecipeIndex.IsMainProduct(r, itemName),
                Tier = SupplyPlanner.TierName(tier),
                Techs = tier == RecipeTier.Available ? new List<string>() : available.MissingTechs(r.Name),
                MachineCount = machinesOf(r.Name),
                Ingredients = r.Ingredients.Select(toDto).ToList(),
                Products = r.Products.Select(toDto).ToList()
            }, tier));
        }

        return options
            .OrderBy(o => o.Dto.Disposal)
            .ThenByDescending(o => o.Dto.Standard)
            .ThenByDescending(o => o.Dto.MachineCount)
            .ThenBy(o => o.Tier)
            .ThenBy(o => o.Dto.Byproduct)
            .ThenBy(o => o.Dto.Name, StringComparer.Ordinal)
            .Select(o => o.Dto).ToList();
    }

    private static RecipeIoDto toDto(RecipeIo io) => new RecipeIoDto { Name = io.Name, Type = io.Type, Amount = io.Amount };

    // ---- Private helpers ----

    private async Task<List<(int? Id, int? ParentId, SupplyNode Node)>> LoadNodesFlatAsync(SqliteConnection conn, int chainId) {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT id, parent_node_id, item_name, item_type, amount_per_craft, source, child_recipe, sort_order, origin
            FROM supply_chain_nodes WHERE chain_id = $cid ORDER BY sort_order";
        cmd.Parameters.AddWithValue("$cid", chainId);
        var list = new List<(int?, int?, SupplyNode)>();
        using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) {
            var node = new SupplyNode {
                Id = r.GetInt32(0),
                ItemName = r.GetString(2),
                ItemType = r.GetString(3),
                AmountPerCraft = r.GetDouble(4),
                Source = r.GetString(5),
                ChildRecipe = r.IsDBNull(6) ? null : r.GetString(6),
                Origin = r.GetString(8),
                Children = new List<SupplyNode>()
            };
            int? parentId = r.IsDBNull(1) ? null : r.GetInt32(1);
            list.Add((node.Id, parentId, node));
        }
        return list;
    }

    private List<SupplyNode> BuildTreeFromFlat(List<(int? Id, int? ParentId, SupplyNode Node)> flat) {
        var roots = new List<SupplyNode>();
        var byId = new Dictionary<int, SupplyNode>();
        foreach (var (id, parentId, node) in flat) {
            if (id.HasValue) byId[id.Value] = node;
            if (parentId == null) roots.Add(node);
        }
        foreach (var (id, parentId, node) in flat) {
            if (parentId.HasValue && byId.TryGetValue(parentId.Value, out var parent)) {
                parent.Children.Add(node);
            }
        }
        return roots;
    }

    private async Task InsertNodesAsync(SqliteConnection conn, int chainId, long? parentId, List<SupplyNode> nodes) {
        for (int i = 0; i < nodes.Count; i++) {
            var n = nodes[i];
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO supply_chain_nodes (chain_id, parent_node_id, item_name, item_type, amount_per_craft, source, child_recipe, sort_order, origin)
                VALUES ($cid, $pid, $n, $t, $a, $s, $r, $o, $g);
                SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$cid", chainId);
            cmd.Parameters.AddWithValue("$pid", parentId != null ? (object)parentId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$n", n.ItemName);
            cmd.Parameters.AddWithValue("$t", n.ItemType);
            cmd.Parameters.AddWithValue("$a", n.AmountPerCraft);
            cmd.Parameters.AddWithValue("$s", n.Source);
            cmd.Parameters.AddWithValue("$r", n.ChildRecipe != null ? (object)n.ChildRecipe : DBNull.Value);
            cmd.Parameters.AddWithValue("$o", i);
            cmd.Parameters.AddWithValue("$g", n.Origin);
            long newId = (long)(await cmd.ExecuteScalarAsync())!;

            if (n.Children.Count > 0) {
                await InsertNodesAsync(conn, chainId, newId, n.Children);
            }
        }
    }
}

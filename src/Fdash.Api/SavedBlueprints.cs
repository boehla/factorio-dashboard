using System.Text.Json;
using System.Text.Json.Nodes;
using Fdash.Analysis.Blueprints;
using Fdash.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Fdash.Api;

/// <summary>Ein gemerkter Blueprint, ohne den String und die Einzelheiten.</summary>
public record SavedBlueprint {
    public int Id { get; init; }
    /// <summary><see cref="SavedBlueprints.Report"/> oder <see cref="SavedBlueprints.Expansion"/>.</summary>
    public string Kind { get; init; } = "";
    public string Surface { get; init; } = "";
    public string Recipe { get; init; } = "";
    public string Item { get; init; } = "";
    /// <summary>Was der Benutzer dazu geschrieben hat.</summary>
    public string Note { get; init; } = "";
    /// <summary>Maschinen im ganzen Block, 0 = keine.</summary>
    public int Machines { get; init; }
    /// <summary>Maschinen im ersten Ausbau, 0 = keiner.</summary>
    public int Initial { get; init; }
    /// <summary>UTC</summary>
    public string CreatedAt { get; init; } = "";
}

public sealed record SavedBlueprintDetails : SavedBlueprint {
    public string? Blueprint { get; init; }
    /// <summary>Bei einer Meldung: request, options (womit wirklich gerechnet wurde) und plan (was herauskam).</summary>
    public JsonElement? Details { get; init; }
}

/// <summary>
/// Blueprints, die spaeter noch gebraucht werden: gemeldete, deren Anordnung besser werden soll, und der ganze Block zu einem
/// Teilausbau. Den spaeter neu zu rechnen ginge nicht, die Suche faende vielleicht eine andere Anordnung.
/// </summary>
public sealed class SavedBlueprints {
    public const string Report = "report";
    public const string Expansion = "expansion";

    public static readonly JsonSerializerOptions Web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    private const string columns = "id, kind, surface, recipe, item, note, machines, initial, created_at";

    private readonly string connStr;
    private readonly SemaphoreSlim gate = new SemaphoreSlim(1);
    private bool ready;

    public SavedBlueprints(IOptions<StorageOptions> storage) {
        connStr = new SqliteConnectionStringBuilder { DataSource = storage.Value.DbPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared }.ToString();
    }

    private async Task<SqliteConnection> openAsync() {
        SqliteConnection conn = new SqliteConnection(connStr);
        await conn.OpenAsync();
        await gate.WaitAsync();
        try {
            if(ready) return conn;
            using(SqliteCommand cmd = conn.CreateCommand()) {
                cmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS saved_blueprints (
                        id              INTEGER PRIMARY KEY AUTOINCREMENT,
                        kind            TEXT NOT NULL,
                        -- Kennung des Strings, damit derselbe Teilausbau nur einmal in der Liste steht.
                        content_key     TEXT,
                        surface         TEXT NOT NULL,
                        recipe          TEXT NOT NULL,
                        item            TEXT NOT NULL,
                        note            TEXT NOT NULL DEFAULT '',
                        machines        INTEGER NOT NULL DEFAULT 0,
                        initial         INTEGER NOT NULL DEFAULT 0,
                        blueprint       TEXT,
                        details         TEXT,
                        created_at      TEXT NOT NULL DEFAULT (datetime('now')),
                        UNIQUE (kind, content_key)
                    );";
                await cmd.ExecuteNonQueryAsync();
            }
            ready = true;
            return conn;
        } finally {
            gate.Release();
        }
    }

    /// <summary>Speichert Einstellungen und Ergebnis, damit sich der Fall spaeter genauso nachrechnen laesst.</summary>
    /// <param name="request">Die Anfrage der Oberflaeche.</param>
    /// <param name="options">Dasselbe samt gemerkter Auswahl, die sich bis dahin wieder aendern kann.</param>
    public Task<int> AddReportAsync(string surface, StationBlockPlan plan, object request, StationBlockOptions options, int initial, string note) {
        JsonObject result = JsonSerializer.SerializeToNode(plan, Web)!.AsObject();
        // Der String steht in seiner eigenen Spalte, der Teilausbau ergibt sich daraus.
        foreach(string name in new[] { "blueprint", "starter", "expansion" }) result.Remove(name);
        JsonObject details = new JsonObject {
            ["request"] = JsonSerializer.SerializeToNode(request, Web), ["options"] = JsonSerializer.SerializeToNode(options, Web), ["plan"] = result
        };
        return addAsync(Report, null, surface, plan, plan.Production?.Machines ?? options.Machines, initial, note, plan.Blueprint, details.ToJsonString(Web));
    }

    /// <summary>Hebt den ganzen Block zu einem Teilausbau auf.</summary>
    public Task<int> AddExpansionAsync(string surface, StationBlockPlan plan) =>
        addAsync(Expansion, plan.BlueprintId + "/" + plan.Starter!.Production!.Machines, surface, plan, plan.Production!.Machines, plan.Starter.Production.Machines, "", plan.Expansion, null);

    private async Task<int> addAsync(string kind, string? key, string surface, StationBlockPlan plan, int machines, int initial, string note, string? blueprint, string? details) {
        using(SqliteConnection conn = await openAsync()) {
            using(SqliteCommand cmd = conn.CreateCommand()) {
                cmd.CommandText = @"INSERT INTO saved_blueprints (kind, content_key, surface, recipe, item, note, machines, initial, blueprint, details)
                    VALUES ($kind, $key, $surface, $recipe, $item, $note, $machines, $initial, $blueprint, $details)
                    ON CONFLICT(kind, content_key) DO UPDATE SET created_at = datetime('now')
                    RETURNING id";
                cmd.Parameters.AddWithValue("$kind", kind);
                cmd.Parameters.AddWithValue("$key", (object?)key ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$surface", surface);
                cmd.Parameters.AddWithValue("$recipe", plan.Recipe);
                cmd.Parameters.AddWithValue("$item", plan.Label);
                cmd.Parameters.AddWithValue("$note", note);
                cmd.Parameters.AddWithValue("$machines", machines);
                cmd.Parameters.AddWithValue("$initial", initial);
                cmd.Parameters.AddWithValue("$blueprint", (object?)blueprint ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$details", (object?)details ?? DBNull.Value);
                return (int)(long)(await cmd.ExecuteScalarAsync())!;
            }
        }
    }

    /// <summary>Die neuesten zuerst.</summary>
    /// <param name="kind">Null = alle Arten.</param>
    public async Task<List<SavedBlueprint>> ListAsync(string? kind = null) {
        List<SavedBlueprint> list = new List<SavedBlueprint>();
        using(SqliteConnection conn = await openAsync()) {
            using(SqliteCommand cmd = conn.CreateCommand()) {
                cmd.CommandText = $"SELECT {columns} FROM saved_blueprints WHERE $kind IS NULL OR kind = $kind ORDER BY created_at DESC, id DESC";
                cmd.Parameters.AddWithValue("$kind", (object?)kind ?? DBNull.Value);
                using(SqliteDataReader r = await cmd.ExecuteReaderAsync()) {
                    while(await r.ReadAsync()) list.Add(read(r, null, null));
                }
            }
        }
        return list;
    }

    public async Task<SavedBlueprintDetails?> GetAsync(int id) {
        using(SqliteConnection conn = await openAsync()) {
            using(SqliteCommand cmd = conn.CreateCommand()) {
                cmd.CommandText = $"SELECT {columns}, blueprint, details FROM saved_blueprints WHERE id = $id";
                cmd.Parameters.AddWithValue("$id", id);
                using(SqliteDataReader r = await cmd.ExecuteReaderAsync()) {
                    if(!await r.ReadAsync()) return null;
                    return read(r, r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : JsonSerializer.Deserialize<JsonElement>(r.GetString(10)));
                }
            }
        }
    }

    private static SavedBlueprintDetails read(SqliteDataReader r, string? blueprint, JsonElement? details) => new SavedBlueprintDetails {
        Id = r.GetInt32(0), Kind = r.GetString(1), Surface = r.GetString(2), Recipe = r.GetString(3), Item = r.GetString(4), Note = r.GetString(5),
        Machines = r.GetInt32(6), Initial = r.GetInt32(7), CreatedAt = r.GetString(8), Blueprint = blueprint, Details = details
    };

    public async Task<bool> DeleteAsync(int id) {
        using(SqliteConnection conn = await openAsync()) {
            using(SqliteCommand cmd = conn.CreateCommand()) {
                cmd.CommandText = "DELETE FROM saved_blueprints WHERE id = $id";
                cmd.Parameters.AddWithValue("$id", id);
                return await cmd.ExecuteNonQueryAsync() > 0;
            }
        }
    }
}

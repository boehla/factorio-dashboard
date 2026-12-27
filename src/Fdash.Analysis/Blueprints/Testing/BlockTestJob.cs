using System.Text;
using System.Text.Json;

namespace Fdash.Analysis.Blueprints.Testing;

/// <summary>
/// Der Auftrag fuer einen Testlauf: Aus dem Plan des Planners wird ein Szenario, das den Block in einer eigenen
/// Factorio-Instanz aufbaut und misst. Gegenstueck ist block-test.lua, das Ergebnis liest <see cref="BlockTestReport"/>.
/// </summary>
public sealed class BlockTestJob {
    private const double ticksPerMinute = 3600;
    private readonly object content;

    /// <summary>So lange misst der Test, wenn der Block eingelaufen ist.</summary>
    public double MeasureMinutes { get; }
    /// <summary>Laenger als das kann der ganze Lauf im Spiel nicht dauern.</summary>
    public int MaxTicks { get; }

    /// <param name="technologies">Forschungsstand des Saves, null = alles erforscht.</param>
    public BlockTestJob(StationBlockPlan plan, IEnumerable<string>? technologies) {
        BlockProduction production = plan.Production is { Ok: true } p && plan.Blueprint != null ? p
            : throw new ArgumentException("the plan has no machines to test", nameof(plan));
        double cycle = 1 / Math.Max(1e-3, CraftsPerMinute(production));
        // Anlagen fuer eigene Zutaten muessen erst selbst anlaufen.
        double patience = production.Site.Count > 0 ? 2 : 1;
        double warmup = Math.Max(12, 8 * cycle + 6) * patience;
        MeasureMinutes = Math.Max(3, 3 * cycle);
        MaxTicks = (int)Math.Min(int.MaxValue / 2, (warmup + MeasureMinutes + 2) * ticksPerMinute);

        Dictionary<string, object> stations = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach(BlockStation s in plan.Stations.Where(s => s.Included)) {
            stations[s.Station] = new { item = s.Item, type = s.Type, role = s.Role, temperature = s.Role == BlockStation.Request ? s.MinTemperature : null };
        }
        content = new {
            blueprint = plan.Blueprint, recipe = plan.Recipe, building = production.Building,
            cellsWide = production.CellsWide, cellsHigh = production.CellsHigh,
            technologies = technologies?.ToList(), stations,
            open = production.Flows.Where(f => f.Source == IngredientSources.Open).ToDictionary(f => f.Item,
                f => new { temperature = plan.Stations.FirstOrDefault(s => s.Role == BlockStation.Request && s.Item == f.Item)?.MinTemperature }),
            warmupTicks = (int)(warmup * ticksPerMinute),
            graceTicks = (int)(Math.Max(1.5, 2 * cycle) * ticksPerMinute),
            deadTicks = (int)((5 + 3 * cycle) * patience * ticksPerMinute),
            measureTicks = (int)(MeasureMinutes * ticksPerMinute)
        };
    }

    /// <summary>Durchlaeufe je Minute, mit denen der Planner eine Maschine rechnet.</summary>
    internal static double CraftsPerMinute(BlockProduction production) =>
        (production.Buildings.FirstOrDefault(b => b.Name == production.Building)?.CraftsPerMin ?? 0) * production.Load;

    /// <summary>Schreibt das Szenario in seinen Ordner.</summary>
    public void WriteTo(string directory) {
        Directory.CreateDirectory(directory);
        JsonSerializerOptions options = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        File.WriteAllText(Path.Combine(directory, "control.lua"), resource("block-test.lua"));
        File.WriteAllText(Path.Combine(directory, "ring.lua"), "return " + LuaString(resource("test-ring.json")));
        File.WriteAllText(Path.Combine(directory, "job.lua"), "return " + LuaString(JsonSerializer.Serialize(content, options)));
    }

    /// <summary>
    /// Text als Lua-Literal. Stationsnamen kann jeder Mitspieler vergeben, der Text darf also nicht aus dem Literal ausbrechen.
    /// </summary>
    internal static string LuaString(string text) {
        string level = "=";
        while(text.Contains("]" + level, StringComparison.Ordinal)) level += "=";
        // Einen Zeilenumbruch direkt nach der Klammer verschluckt Lua.
        return $"[{level}[\n{text}]{level}]";
    }

    private static string resource(string name) {
        using(Stream? stream = typeof(BlockTestJob).Assembly.GetManifestResourceStream(name)) {
            using(StreamReader reader = new StreamReader(stream ?? throw new InvalidOperationException($"{name} is not embedded"), Encoding.UTF8)) {
                return reader.ReadToEnd();
            }
        }
    }
}

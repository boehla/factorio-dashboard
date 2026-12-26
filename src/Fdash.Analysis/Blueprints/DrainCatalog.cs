using System.Text.Json.Nodes;
using Fdash.Analysis.Blueprints.Layout;
using Fdash.Core;

namespace Fdash.Analysis.Blueprints;

/// <summary>
/// Die Bausteine, die ein Nebenprodukt im Block vernichten: Verbrenner mit eigener Holzversorgung fuer Items,
/// Entlueftung oder Schluckloch fuer Fluids. Sie stammen aus den gebauten Bloecken des Saves und sind dort und
/// im Testfeld gelaufen (docs/blueprint-generator-machbarkeit.md).
/// </summary>
internal static class DrainCatalog {
    private const string burner = "py-incineration";
    // Reserve fuer Leerlauf der Inserter am Verbrenner.
    private const double margin = 0.85;

    private static readonly Lazy<JsonArray> modules = new Lazy<JsonArray>(load);

    /// <summary>
    /// Bausteine fuer eine Ware, die liebsten zuerst; leer, wenn das Spiel sie nicht vernichten kann oder die
    /// Gebaeude noch nicht erforscht sind.
    /// </summary>
    /// <param name="overflow">Nur Ueberschuss: bei Fluids mit Ventil davor. Items regelt der Splitter vor der Station.</param>
    public static List<DrainModule> For(string ware, bool fluid, bool overflow, ProductionCatalog catalog) {
        List<DrainModule> list = new List<DrainModule>();
        foreach(JsonNode? node in modules.Value) {
            JsonObject m = node!.AsObject();
            string category = (string)m["category"]!;
            if((category != burner) != fluid || (fluid && (bool)m["overflow"]! != overflow)) continue;
            RecipeProto? recipe = catalog.VoidRecipe(ware, category);
            CrafterProto? crafter = catalog.Crafters.FirstOrDefault(c => c.Categories.Contains(category) && !c.Hidden && c.Item != null && catalog.CanBuild(c.Item));
            if(recipe == null || crafter == null) continue;

            List<LayoutEntity> entities = new List<LayoutEntity>();
            Dictionary<int, int> index = new Dictionary<int, int>();
            foreach(JsonNode? part in m["entities"]!.AsArray()) {
                JsonObject e = part!.DeepClone().AsObject();
                index[(int)e["id"]!] = entities.Count;
                string name = (string)e["name"]!;
                double x = (double)e["position"]!["x"]!, y = (double)e["position"]!["y"]!;
                int direction = e["direction"] == null ? 0 : (int)e["direction"]!;
                foreach(string key in new[] { "id", "name", "position", "direction" }) e.Remove(key);
                entities.Add(new LayoutEntity(name, x, y, direction, e));
            }
            if(entities.Select(e => e.Name).Distinct().Any(n => !buildable(n, catalog))) continue;
            double perSecond = recipe.Ingredients[0].Amount * crafter.Speed / recipe.EnergyRequired;
            if(!fluid) {
                LogisticProto? feeder = catalog.Logistics.GetValueOrDefault((string)m["feeder"]!);
                double hand = feeder is { RotationSpeed: > 0 } ? ProductionCatalog.PerSecond(feeder) : 0.83;
                perSecond = Math.Min(perSecond * (int)m["burners"]!, hand * (int)m["feeders"]! * margin);
            }
            JsonObject port = m["port"]!.AsObject();
            list.Add(new DrainModule((string)m["name"]!, (int)m["width"]!, (int)m["height"]!, perSecond,
                new Tile((int)port["x"]!, (int)port["y"]!), (int)port["direction"]!, entities,
                m["wires"]!.AsArray().Select(w => new LayoutWire(index[(int)w![0]!], (int)w[1]!, index[(int)w[2]!], (int)w[3]!)).ToList()));
        }
        return list;
    }

    private static bool buildable(string entity, ProductionCatalog catalog) =>
        catalog.Crafter(entity) is not CrafterProto c || (c.Item != null && catalog.CanBuild(c.Item));

    private static JsonArray load() {
        using(Stream? resource = typeof(DrainCatalog).Assembly.GetManifestResourceStream("drain-modules.json")) {
            return JsonNode.Parse(resource ?? throw new InvalidOperationException("drain-modules.json is not embedded"))!.AsArray();
        }
    }
}

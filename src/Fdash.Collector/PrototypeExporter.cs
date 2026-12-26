using System.Text.Json;
using Fdash.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fdash.Collector;

/// <summary>
/// Laedt den Prototyp-Export des Mods (<c>script-output/fdash/prototypes.json</c>).
///
/// Der Mod schreibt die Datei beim ersten Start und nach jeder Mod-Aenderung,
/// gestueckelt ueber mehrere Ticks. Eingelesen wird sie beim ersten Auftauchen
/// und erneut, sobald sich ihr Schreibzeitpunkt aendert (Mod- oder Spiel-Update,
/// z.B. 2.0 -> 2.1, laufen sonst bis zum Neustart mit veralteten Rezepten). Sie
/// liefert Rezeptstruktur, Ressourcen-Metadaten und Fluidnamen fuer den
/// Abhaengigkeitsgraphen.
/// </summary>
public sealed class PrototypeExporter {
    private readonly CollectorOptions options;
    private readonly ILogger<PrototypeExporter> log;

    public bool Loaded { get; private set; }

    /// <summary>Einmal kaputt gelesen — nicht bei jedem Poll erneut versuchen.</summary>
    private bool failed;

    /// <summary>Schreibzeitpunkt der Datei beim letzten Lese- oder Fehlversuch.</summary>
    private DateTime fileStamp;

    public IReadOnlyDictionary<string, ResourceProto> Resources { get; private set; }
        = new Dictionary<string, ResourceProto>();
    public IReadOnlyDictionary<string, RecipeProto> Recipes { get; private set; }
        = new Dictionary<string, RecipeProto>();
    public IReadOnlyList<string> OreItems { get; private set; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, string> IconStems { get; private set; }
        = new Dictionary<string, string>();
    public IReadOnlyList<string> FluidNames { get; private set; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, TechProto> Technologies { get; private set; }
        = new Dictionary<string, TechProto>();

    /// <summary>Rezeptname -&gt; Technologien, die es freischalten. Aus den Effekten
    /// invertiert; beantwortet "welche Forschung loest diesen Engpass".</summary>
    public IReadOnlyDictionary<string, List<string>> UnlockedBy { get; private set; }
        = new Dictionary<string, List<string>>();

    /// <summary>Gebaeude, die Rezepte ausfuehren. Leer bei Exporten vor Mod 0.4.0.</summary>
    public IReadOnlyList<CrafterProto> Crafters { get; private set; } = Array.Empty<CrafterProto>();

    /// <summary>Item -&gt; Brennstoff, bei dessen Verbrennung es uebrig bleibt.
    /// Solche Items (leere Brennstoffzellen) stehen in keinem Rezept.</summary>
    public IReadOnlyDictionary<string, string> BurntFrom { get; private set; }
        = new Dictionary<string, string>();

    public PrototypeExporter(IOptions<CollectorOptions> options, ILogger<PrototypeExporter> log) {
        this.options = options.Value;
        this.log = log;
    }

    private string? path {
        get {
            if(string.IsNullOrWhiteSpace(options.ScriptOutputPath)) return null;
            return Path.Combine(
                Environment.ExpandEnvironmentVariables(options.ScriptOutputPath!),
                "fdash", "prototypes.json");
        }
    }

    /// <summary>
    /// Versucht zu laden. Liefert false, solange die Datei fehlt oder noch
    /// geschrieben wird — der Aufrufer probiert es dann spaeter erneut. Hat sich
    /// die Datei seit dem letzten Laden geaendert, wird neu eingelesen; bis das
    /// gelingt, bleiben die alten Daten stehen.
    /// </summary>
    public async Task<bool> TryLoadAsync(CancellationToken ct) {
        string? p = path;
        if(p == null) {
            if(!Loaded && !failed) {
                failed = true;
                log.LogWarning("Collector:ScriptOutputPath is not set — prototype data (recipe graph, ore metadata) stays empty.");
            }
            return Loaded;
        }
        if(!File.Exists(p)) return Loaded;
        DateTime stamp = File.GetLastWriteTimeUtc(p);
        if(stamp == fileStamp && (Loaded || failed)) return Loaded;
        // Neue Datei -> ein frueherer Lesefehler gilt nicht mehr.
        failed = false;

        try {
            await using(FileStream fs = new FileStream(p, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete)) {
                using(JsonDocument doc = await JsonDocument.ParseAsync(fs, cancellationToken: ct)) {
                    load(doc.RootElement);
                }
            }
            if(Loaded) log.LogInformation("prototypes.json changed — reloaded ({Recipes} recipes).", Recipes.Count);
            fileStamp = stamp;
            Loaded = true;
            return true;
        } catch(JsonException) {
            // Wird gerade geschrieben (der Mod haengt blockweise an) — spaeter erneut.
            return Loaded;
        } catch(IOException) {
            return Loaded;
        } catch(Exception ex) {
            // Alles andere ist ein Fehler in der Datei selbst, nicht ein
            // Zeitproblem. Dieselbe Datei erneut zu lesen
            // liefert dasselbe Ergebnis und flutet nur das Log (und trieb den
            // Collector vorher in seinen Backoff, weil der Fehler bis dorthin
            // durchschlug).
            fileStamp = stamp;
            if(!failed) {
                failed = true;
                log.LogError(ex, "prototypes.json could not be read — recipe graph and technologies "
                    + "stay empty. Re-export with remote.call('fdash','export_prototypes') after fixing.");
            }
            return false;
        }
    }

    private void load(JsonElement root) {
        Dictionary<string, ResourceProto> res = new();
        List<string> ores = new();
        if(root.TryGetProperty("resources", out JsonElement r) && r.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in r.EnumerateObject()) {
                string? product = p.Value.TryGetProperty("product", out JsonElement pr) && pr.ValueKind == JsonValueKind.String
                    ? pr.GetString() : null;
                res[p.Name] = new ResourceProto {
                    Infinite = p.Value.TryGetProperty("infinite", out JsonElement i) && i.ValueKind == JsonValueKind.True,
                    MiningTime = p.Value.TryGetProperty("mining_time", out JsonElement mt) && mt.ValueKind == JsonValueKind.Number
                        ? mt.GetDouble() : 1,
                    Normal = p.Value.TryGetProperty("normal", out JsonElement n) && n.ValueKind == JsonValueKind.Number
                        ? n.GetDouble() : null,
                    Product = product
                };
                if(product != null && !ores.Contains(product)) ores.Add(product);
            }
        }
        Resources = res;
        OreItems = ores;

        Dictionary<string, RecipeProto> recipes = new(StringComparer.Ordinal);
        if(root.TryGetProperty("recipes", out JsonElement rc) && rc.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in rc.EnumerateObject()) {
                string? category = p.Value.TryGetProperty("category", out JsonElement cat) && cat.ValueKind == JsonValueKind.String
                    ? cat.GetString() : null;
                List<string> categories = strList(p.Value, "cats");
                if(categories.Count == 0 && category != null) categories.Add(category);
                recipes[p.Name] = new RecipeProto {
                    Name = p.Name,
                    EnergyRequired = p.Value.TryGetProperty("e", out JsonElement er) && er.ValueKind == JsonValueKind.Number
                        ? er.GetDouble() : 0.5,
                    Category = category,
                    Categories = categories,
                    MainProduct = p.Value.TryGetProperty("main", out JsonElement mn) && mn.ValueKind == JsonValueKind.String
                        ? mn.GetString() : null,
                    Hidden = p.Value.TryGetProperty("hid", out JsonElement hd) && hd.ValueKind == JsonValueKind.True,
                    AllowProductivity = p.Value.TryGetProperty("prodmod", out JsonElement pm) && pm.ValueKind == JsonValueKind.True,
                    Ingredients = parseIo(p.Value, "ing"),
                    Products = parseIo(p.Value, "prod")
                };
            }
        }
        Recipes = recipes;

        Dictionary<string, string> stems = new();
        if(root.TryGetProperty("icon_stems", out JsonElement icst) && icst.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in icst.EnumerateObject()) {
                string? stem = p.Value.GetString();
                if(!string.IsNullOrEmpty(stem)) stems[p.Name] = stem;
            }
        }
        IconStems = stems;

        List<string> fluidNames = new();
        if(root.TryGetProperty("fluid_names", out JsonElement fn) && fn.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in fn.EnumerateObject()) fluidNames.Add(p.Name);
        }
        FluidNames = fluidNames;

        // Technologien gibt es erst ab Mod 0.2.0; aeltere Exporte lassen den
        // Block weg, alles andere funktioniert unveraendert weiter.
        Dictionary<string, TechProto> techs = new();
        Dictionary<string, List<string>> unlockedBy = new(StringComparer.Ordinal);
        if(root.TryGetProperty("technologies", out JsonElement tc) && tc.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in tc.EnumerateObject()) {
                TechProto tech = new TechProto {
                    Name = p.Name,
                    Prerequisites = strList(p.Value, "pre"),
                    UnlockedRecipes = strList(p.Value, "unlocks"),
                    UnitCount = p.Value.TryGetProperty("count", out JsonElement uc) && uc.ValueKind == JsonValueKind.Number
                        ? uc.GetDouble() : 0,
                    UnitEnergy = p.Value.TryGetProperty("e", out JsonElement ue) && ue.ValueKind == JsonValueKind.Number
                        ? ue.GetDouble() : 0,
                    Packs = parseIo(p.Value, "packs"),
                    // Unendliche Technologien melden max_level = 4294967295 —
                    // das passt in kein int und bedeutet ohnehin "kein Limit".
                    MaxLevel = p.Value.TryGetProperty("max_level", out JsonElement ml) && ml.ValueKind == JsonValueKind.Number
                        && ml.GetDouble() is double lvl && lvl < int.MaxValue ? (int)lvl : null,
                    Upgrade = p.Value.TryGetProperty("upgrade", out JsonElement up) && up.ValueKind == JsonValueKind.True
                };
                techs[p.Name] = tech;
                // Umgekehrter Index: "welche Forschung schaltet dieses Rezept frei"
                // ist die Frage, die bei einem Engpass wirklich gestellt wird.
                foreach(string recipe in tech.UnlockedRecipes) {
                    if(!unlockedBy.TryGetValue(recipe, out List<string>? list)) {
                        list = new List<string>();
                        unlockedBy[recipe] = list;
                    }
                    list.Add(p.Name);
                }
            }
        }
        Technologies = techs;
        UnlockedBy = unlockedBy;

        // Beides erst ab Mod 0.4.0; aeltere Exporte lassen die Felder weg.
        List<CrafterProto> crafters = new();
        if(root.TryGetProperty("crafters", out JsonElement cr) && cr.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in cr.EnumerateObject()) {
                crafters.Add(new CrafterProto {
                    Name = p.Name,
                    Categories = strList(p.Value, "cats"),
                    Speed = p.Value.TryGetProperty("speed", out JsonElement sp) && sp.ValueKind == JsonValueKind.Number
                        ? sp.GetDouble() : 1,
                    ModuleSlots = p.Value.TryGetProperty("modules", out JsonElement mo) && mo.ValueKind == JsonValueKind.Number
                        ? (int)mo.GetDouble() : 0,
                    Item = p.Value.TryGetProperty("item", out JsonElement ci) && ci.ValueKind == JsonValueKind.String
                        ? ci.GetString() : null
                });
            }
        }
        Crafters = crafters;

        Dictionary<string, string> burntFrom = new(StringComparer.Ordinal);
        if(root.TryGetProperty("items", out JsonElement its) && its.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in its.EnumerateObject()) {
                if(p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("burnt", out JsonElement bu)
                    && bu.ValueKind == JsonValueKind.String) burntFrom.TryAdd(bu.GetString()!, p.Name);
            }
        }
        BurntFrom = burntFrom;

        log.LogInformation("Loaded {Res} resources, {Rec} recipes, {Tech} technologies, {Stem} icon stems, {Fluid} fluids.",
            res.Count, recipes.Count, techs.Count, stems.Count, fluidNames.Count);
    }

    private static List<string> strList(JsonElement e, string prop) {
        List<string> list = new();
        if(e.TryGetProperty(prop, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array) {
            foreach(JsonElement item in arr.EnumerateArray()) {
                string? s = item.GetString();
                if(!string.IsNullOrEmpty(s)) list.Add(s);
            }
        }
        return list;
    }

    /// <summary>Kompakte {n=name, t=type, a=amount}-Liste aus einem Rezept-Eintrag.</summary>
    private static List<RecipeIo> parseIo(JsonElement recipe, string prop) {
        List<RecipeIo> list = new();
        if(recipe.TryGetProperty(prop, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array) {
            foreach(JsonElement e in arr.EnumerateArray()) {
                string? name = e.TryGetProperty("n", out JsonElement n) ? n.GetString() : null;
                if(string.IsNullOrEmpty(name)) continue;
                string type = e.TryGetProperty("t", out JsonElement t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()! : "item";
                double amount = e.TryGetProperty("a", out JsonElement a) && a.ValueKind == JsonValueKind.Number
                    ? a.GetDouble() : 1;
                list.Add(new RecipeIo { Name = name, Type = type, Amount = amount });
            }
        }
        return list;
    }
}

public sealed record ResourceProto {
    public bool Infinite { get; init; }
    public double MiningTime { get; init; } = 1;
    public double? Normal { get; init; }
    public string? Product { get; init; }
}

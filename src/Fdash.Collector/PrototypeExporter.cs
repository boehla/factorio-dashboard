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

    /// <summary>Belts, Inserter, Rohre, Masten usw. nach Entity-Name. Wie die
    /// drei folgenden leer bei Exporten vor Mod 0.6.0.</summary>
    public IReadOnlyDictionary<string, LogisticProto> Logistics { get; private set; }
        = new Dictionary<string, LogisticProto>();
    public IReadOnlyDictionary<string, ModuleProto> Modules { get; private set; }
        = new Dictionary<string, ModuleProto>();
    public IReadOnlyDictionary<string, ItemProto> Items { get; private set; }
        = new Dictionary<string, ItemProto>();
    public IReadOnlyDictionary<string, FluidProto> Fluids { get; private set; }
        = new Dictionary<string, FluidProto>();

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
                    ModuleCategories = p.Value.TryGetProperty("modcat", out _) ? strList(p.Value, "modcat") : null,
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
        PrototypeParts parts = new PrototypeParts(root);
        List<CrafterProto> crafters = new();
        if(root.TryGetProperty("crafters", out JsonElement cr) && cr.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in cr.EnumerateObject()) crafters.Add(parts.Crafter(p.Name, p.Value));
        }
        Crafters = crafters;

        Dictionary<string, string> burntFrom = new(StringComparer.Ordinal);
        Dictionary<string, ItemProto> items = new(StringComparer.Ordinal);
        if(root.TryGetProperty("items", out JsonElement its) && its.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in its.EnumerateObject()) {
                if(p.Value.ValueKind != JsonValueKind.Object) continue;
                if(p.Value.TryGetProperty("burnt", out JsonElement bu)
                    && bu.ValueKind == JsonValueKind.String) burntFrom.TryAdd(bu.GetString()!, p.Name);
                // Ohne Stapelgroesse stammt die Datei aus einem aelteren Mod.
                if(p.Value.TryGetProperty("st", out _)) items[p.Name] = parts.Item(p.Name, p.Value);
            }
        }
        BurntFrom = burntFrom;
        Items = items;

        // Ab Mod 0.6.0.
        Dictionary<string, LogisticProto> logistics = new(StringComparer.Ordinal);
        if(root.TryGetProperty("logistics", out JsonElement lo) && lo.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in lo.EnumerateObject()) logistics[p.Name] = parts.Logistic(p.Name, p.Value);
        }
        Logistics = logistics;

        Dictionary<string, ModuleProto> modules = new(StringComparer.Ordinal);
        if(root.TryGetProperty("modules", out JsonElement mods) && mods.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in mods.EnumerateObject()) modules[p.Name] = parts.Module(p.Name, p.Value);
        }
        Modules = modules;

        // Der Export nennt nur Fluids, die vom Standard abweichen; hier stehen alle.
        Dictionary<string, FluidProto> fluids = new(StringComparer.Ordinal);
        if(root.TryGetProperty("fluids", out JsonElement fl) && fl.ValueKind == JsonValueKind.Object) {
            foreach(string name in fluidNames) {
                fluids[name] = fl.TryGetProperty(name, out JsonElement f) ? parts.Fluid(name, f) : new FluidProto { Name = name };
            }
        }
        Fluids = fluids;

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

    private static double? numOrNull(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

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
                list.Add(new RecipeIo {
                    Name = name,
                    Type = type,
                    Amount = amount,
                    FluidBoxIndex = (int?)numOrNull(e, "fi"),
                    ExtraFluidBoxes = e.TryGetProperty("fo", out JsonElement fo) && fo.ValueKind == JsonValueKind.Array
                        ? fo.EnumerateArray().Select(i => i.GetInt32()).ToList() : null,
                    MinTemperature = numOrNull(e, "t1"),
                    MaxTemperature = numOrNull(e, "t2"),
                    Temperature = numOrNull(e, "tp"),
                    IgnoredByProductivity = numOrNull(e, "ip")
                });
            }
        }
        return list;
    }
}

/// <summary>
/// Uebersetzt die kurzen Schluessel der Gebaeude- und Logistik-Eintraege. Was sie
/// bedeuten und welcher Standardwert bei einem fehlenden gilt, steht am Schreiber
/// (<c>mod/fdash-exporter/scripts/protoexport.lua</c>); beide Seiten gehoeren zusammen.
/// </summary>
internal sealed class PrototypeParts {
    private readonly List<List<string>> fluidCats;
    private readonly List<List<string>> moduleCats;
    private readonly List<List<string>> effects;

    public PrototypeParts(JsonElement root) {
        fluidCats = lists(root, "fluid_cats");
        moduleCats = lists(root, "module_cats");
        effects = lists(root, "effects");
    }

    public CrafterProto Crafter(string name, JsonElement e) {
        int slots = (int)num(e, "modules");
        int width = (int)num(e, "w");
        return new CrafterProto {
            Name = name,
            Categories = strings(e, "cats"),
            Speed = num(e, "speed", 1),
            ModuleSlots = slots,
            BaseSpeed = num(e, "bs"),
            BaseProductivity = num(e, "bp"),
            Item = str(e, "item"),
            Type = str(e, "typ") ?? "assembling-machine",
            Hidden = flag(e, "hid"),
            Width = width,
            Height = (int)num(e, "h", width),
            Rotatable = !flag(e, "norot"),
            Mirrorable = !flag(e, "nomir"),
            Ground = str(e, "ground"),
            Energy = energy(e),
            FluidBoxes = fluidBoxes(e),
            FluidBoxesAlwaysOn = flag(e, "fbon"),
            OutputAt = offset(e, "out"),
            FixedRecipe = str(e, "fixed"),
            MaxItemIngredients = (int?)numOrNull(e, "maxin"),
            MaxItemProducts = (int?)numOrNull(e, "maxout"),
            ModuleEffects = slots > 0 ? pick(effects, e, "eff") ?? new() : new(),
            ModuleCategories = slots > 0 ? pick(moduleCats, e, "mcat") : null,
            SurfaceConditions = objects(e, "surf")
                .Select(s => new SurfaceConditionProto(str(s, "p") ?? "", numOrNull(s, "min"), numOrNull(s, "max"))).ToList()
        };
    }

    public LogisticProto Logistic(string name, JsonElement e) {
        int width = (int)num(e, "w", 1);
        List<FluidBoxProto> boxes = fluidBoxes(e);
        return new LogisticProto {
            Name = name,
            Type = str(e, "t") ?? "",
            Item = str(e, "item") ?? name,
            Hidden = flag(e, "hid"),
            Width = width,
            Height = (int)num(e, "h", width),
            Energy = energy(e),
            FluidBoxes = boxes,
            ItemsPerSecond = num(e, "v"),
            Underground = str(e, "ug"),
            Splitter = str(e, "sp"),
            // Beim Rohr steht die Distanz am Anschluss, beim Belt am Eintrag.
            MaxDistance = (int)num(e, "max", boxes.SelectMany(b => b.Connections)
                .Select(c => c.UndergroundDistance).DefaultIfEmpty(0).Max()),
            RotationSpeed = num(e, "rs"),
            ExtensionSpeed = num(e, "es"),
            Pickup = offset(e, "pick"),
            Drop = offset(e, "drop"),
            FilterSlots = (int)num(e, "flt"),
            Bulk = flag(e, "bulk"),
            StackBonus = (int)num(e, "sb"),
            BeltStack = (int)num(e, "bs", 1),
            Capacity = num(e, "cap"),
            FluidPerSecond = num(e, "fps"),
            Mode = str(e, "mode"),
            Threshold = num(e, "thr"),
            SupplyRadius = num(e, "area"),
            WireDistance = num(e, "wire"),
            Slots = (int)num(e, "slots")
        };
    }

    public ModuleProto Module(string name, JsonElement e) {
        Dictionary<string, double> values = new(StringComparer.Ordinal);
        if(e.TryGetProperty("eff", out JsonElement eff) && eff.ValueKind == JsonValueKind.Object) {
            foreach(JsonProperty p in eff.EnumerateObject()) values[p.Name] = p.Value.GetDouble();
        }
        return new ModuleProto {
            Name = name, Category = str(e, "cat") ?? "", Tier = (int)num(e, "tier"), Effects = values
        };
    }

    public ItemProto Item(string name, JsonElement e) => new ItemProto {
        Name = name, StackSize = (int)num(e, "st"), FuelValue = num(e, "fuel"), FuelCategories = strings(e, "fc"), Burnt = str(e, "burnt")
    };

    public FluidProto Fluid(string name, JsonElement e) => new FluidProto {
        Name = name, FuelValue = num(e, "fuel"), DefaultTemperature = num(e, "temp", 15)
    };

    private static EnergyProto energy(JsonElement e) {
        string type = str(e, "en") ?? "electric";
        double usage = num(e, "eu");
        bool heated = e.TryGetProperty("heat", out JsonElement heat) && heat.ValueKind == JsonValueKind.Object;
        return new EnergyProto {
            Type = type,
            UsageW = usage,
            DrainW = type == "electric" ? num(e, "dr", usage / 30) : 0,
            Effectivity = num(e, "ef", 1),
            FuelCategories = strings(e, "fc"),
            BurnsFluid = flag(e, "burn"),
            FluidPerSecond = num(e, "fu"),
            HeatMinTemperature = heated ? numOrNull(heat, "t") : null,
            HeatConnections = heated ? connections(heat, FluidBoxProto.Both) : new()
        };
    }

    private List<FluidBoxProto> fluidBoxes(JsonElement e) {
        List<FluidBoxProto> list = new();
        foreach(JsonElement b in objects(e, "fb")) {
            string kind = flow(b, "k") ?? FluidBoxProto.None;
            list.Add(new FluidBoxProto {
                Kind = kind,
                Energy = flag(b, "e"),
                Filter = str(b, "f"),
                Volume = num(b, "v"),
                MinTemperature = numOrNull(b, "t1"),
                MaxTemperature = numOrNull(b, "t2"),
                Categories = pick(fluidCats, b, "cc") ?? new(),
                Connections = connections(b, kind == FluidBoxProto.None ? FluidBoxProto.Both : kind)
            });
        }
        return list;
    }

    private static List<FluidConnectionProto> connections(JsonElement e, string defaultFlow) =>
        objects(e, "c").Select(c => new FluidConnectionProto {
            X = num(c, "x"),
            Y = num(c, "y"),
            Direction = (int)num(c, "d"),
            Flow = flow(c, "fl") ?? defaultFlow,
            UndergroundDistance = (int)num(c, "ug"),
            Linked = flag(c, "l")
        }).ToList();

    private static string? flow(JsonElement e, string prop) => str(e, prop) switch {
        "i" => FluidBoxProto.Input,
        "o" => FluidBoxProto.Output,
        "io" => FluidBoxProto.Both,
        _ => null
    };

    /// <summary>Liste zur Nummer in <paramref name="prop"/>: 1-basiert, fehlt = 1, 0 = keine.</summary>
    private static List<string>? pick(List<List<string>> known, JsonElement e, string prop) {
        int i = (int)num(e, prop, 1);
        return i > 0 && i <= known.Count ? known[i - 1] : null;
    }

    private static List<List<string>> lists(JsonElement root, string kind) {
        List<List<string>> list = new();
        if(!root.TryGetProperty("sets", out JsonElement sets) || sets.ValueKind != JsonValueKind.Object
            || !sets.TryGetProperty(kind, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return list;
        // Eine leere Lua-Tabelle kommt als {} an, zaehlt aber als eigene Nummer.
        foreach(JsonElement e in arr.EnumerateArray()) {
            list.Add(e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(s => s.GetString() ?? "").ToList() : new());
        }
        return list;
    }

    private static IEnumerable<JsonElement> objects(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object) : Enumerable.Empty<JsonElement>();

    private static List<string> strings(JsonElement e, string prop) {
        List<string> list = new();
        if(e.TryGetProperty(prop, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array) {
            foreach(JsonElement s in arr.EnumerateArray()) {
                if(s.ValueKind == JsonValueKind.String) list.Add(s.GetString()!);
            }
        }
        return list;
    }

    private static TileOffset? offset(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 2
            ? new TileOffset(v[0].GetDouble(), v[1].GetDouble()) : null;

    private static string? str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double num(JsonElement e, string prop, double fallback = 0) => numOrNull(e, prop) ?? fallback;

    private static double? numOrNull(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static bool flag(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.True;
}

public sealed record ResourceProto {
    public bool Infinite { get; init; }
    public double MiningTime { get; init; } = 1;
    public double? Normal { get; init; }
    public string? Product { get; init; }
}

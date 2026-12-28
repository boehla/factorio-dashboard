using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fdash.Collector;

/// <summary>
/// Die Namen, die im Spiel stehen („Antimony (grade 4)“ statt sb-grade-04). Der Mod kann sie auf dem Server nicht
/// uebersetzen, deshalb kommen sie wie die Icons aus den Dateien von Spiel und Mods.
/// </summary>
public sealed partial class GameNames {
    private readonly IconOptions options;
    private readonly ILogger<GameNames> log;
    private readonly Lazy<(Dictionary<string, string> Locale, DataRawNames Raw)> data;

    public GameNames(IOptions<IconOptions> options, ILogger<GameNames> log) {
        this.options = options.Value;
        this.log = log;
        data = new Lazy<(Dictionary<string, string>, DataRawNames)>(load);
    }

    public string Language => string.IsNullOrWhiteSpace(options.Language) ? "en" : options.Language;

    // Rezepte, die Mods aus jedem Item ableiten: Endung und der Text dazu.
    private static readonly (string Suffix, string Key)[] derived = { ("-recycling", "recipe-name.recycling"), ("-pyvoid", "recipe-name.py-void") };

    public string? Item(string name) => resolve("item", name) ?? resolve("fluid", name) ?? Building(name) ?? resolve("equipment", name);

    public string? Building(string name) => resolve("entity", name);

    /// <param name="product">Danach heisst das Rezept, wenn es keinen eigenen Namen hat.</param>
    public string? Recipe(string name, string? product) {
        // Sonst hiessen sie alle nach ihrem Ergebnis, etwa 450-mal „Empty barrel“.
        foreach((string suffix, string key) in derived) {
            if(!name.EndsWith(suffix, StringComparison.Ordinal) || Item(name[..^suffix.Length]) is not string source) continue;
            if(Render(new GameText(key, new[] { new GameText(source, null) }), data.Value.Locale) is string text) return shown(text);
        }
        return resolve("recipe", name) ?? (product == null ? null : Item(product));
    }

    public string? Technology(string name) {
        if(resolve("technology", name) is string own) return own;
        // "mining-productivity-3" ist im Spiel Stufe 3 von "mining-productivity".
        Match level = Level().Match(name);
        return level.Success && resolve("technology", level.Groups[1].Value) is string title ? $"{title} {level.Groups[2].Value}" : null;
    }

    private string? resolve(string kind, string name) {
        (Dictionary<string, string> locale, DataRawNames raw) = data.Value;
        if(raw.Names.TryGetValue((kind, name), out GameText? text)) return shown(Render(text, locale));
        if(locale.TryGetValue($"{kind}-name.{name}", out string? plain)) return shown(Render(GameText.Key($"{kind}-name.{name}"), locale));
        return kind == "item" && raw.Places.TryGetValue(name, out string? building) ? resolve("entity", building) : null;
    }

    private static string? shown(string? text) {
        if(text == null) return null;
        string clean = Tags().Replace(text, "").Trim();
        return clean == "" ? null : clean;
    }

    /// <summary>Setzt einen Text zusammen wie das Spiel; null, wenn eine Uebersetzung fehlt.</summary>
    public static string? Render(GameText text, IReadOnlyDictionary<string, string> locale) {
        if(text.Parts == null) return text.Text;
        if(text.Text == "?") return text.Parts.Select(p => Render(p, locale)).FirstOrDefault(p => p != null);
        List<string?> parts = text.Parts.Select(p => Render(p, locale)).ToList();
        if(text.Text == "") return parts.Contains(null) ? null : string.Concat(parts);
        if(!locale.TryGetValue(text.Text, out string? pattern)) return null;
        bool missing = false;
        string result = Parameter().Replace(pattern, m => {
            if(m.Groups[1].Success) {
                int index = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1;
                if(index < 0 || index >= parts.Count) return "";
                if(parts[index] == null) missing = true;
                return parts[index] ?? "";
            }
            return locale.GetValueOrDefault($"{m.Groups[2].Value.ToLowerInvariant()}-name.{m.Groups[3].Value}") ?? m.Groups[3].Value;
        });
        return missing ? null : result;
    }

    /// <summary>Liest eine Sprachdatei: Abschnitte in eckigen Klammern, darunter Schluessel=Text.</summary>
    public static void ReadLocale(string text, Dictionary<string, string> into) {
        string section = "";
        foreach(string line in text.TrimStart('\uFEFF').Split('\n')) {
            string t = line.Trim('\r', ' ', '\t');
            if(t.Length == 0 || t[0] is ';' or '#') continue;
            if(t[0] == '[' && t[^1] == ']') {
                section = t[1..^1].Trim();
                continue;
            }
            int eq = t.IndexOf('=');
            if(eq > 0) into[section == "" ? t[..eq].Trim() : $"{section}.{t[..eq].Trim()}"] = t[(eq + 1)..].Replace("\\n", " ");
        }
    }

    private (Dictionary<string, string>, DataRawNames) load() {
        Dictionary<string, string> locale = new Dictionary<string, string>(StringComparer.Ordinal);
        DataRawNames raw = new DataRawNames();
        if(!options.Enabled) return (locale, raw);
        try {
            string? data = ModFolder.Expand(options.FactorioDataPath), mods = ModFolder.Expand(options.ModsPath), dump = ModFolder.Expand(options.DataRawDumpPath);
            if(Directory.Exists(data)) foreach(string dir in Directory.EnumerateDirectories(data)) readFolder(dir, locale);
            if(Directory.Exists(mods)) {
                foreach(string mod in ModFolder.Active(mods)) {
                    if(Directory.Exists(mod)) readFolder(mod, locale);
                    else readZip(mod, locale);
                }
            }
            if(File.Exists(dump)) raw = DataRawNames.Parse(dump);
            log.LogInformation("Game names loaded: {Texts} texts in {Language}, {Names} composed names.", locale.Count, Language, raw.Names.Count);
        } catch(Exception ex) {
            log.LogWarning(ex, "Game names could not be loaded, internal names are shown instead");
        }
        return (locale, raw);
    }

    private void readFolder(string mod, Dictionary<string, string> locale) {
        string dir = Path.Combine(mod, "locale", Language);
        if(!Directory.Exists(dir)) return;
        foreach(string file in Directory.EnumerateFiles(dir, "*.cfg")) ReadLocale(File.ReadAllText(file, Encoding.UTF8), locale);
    }

    private void readZip(string zip, Dictionary<string, string> locale) {
        try {
            using(ZipArchive archive = ZipFile.OpenRead(zip)) {
                string folder = $"/locale/{Language}/";
                foreach(ZipArchiveEntry e in archive.Entries) {
                    int at = e.FullName.IndexOf(folder, StringComparison.OrdinalIgnoreCase);
                    // Nur direkt im Mod-Ordner, nicht in mitgelieferten Beispielen.
                    if(at < 0 || e.FullName.IndexOf('/') != at || !e.FullName.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)) continue;
                    using(StreamReader reader = new StreamReader(e.Open(), Encoding.UTF8)) ReadLocale(reader.ReadToEnd(), locale);
                }
            }
        } catch(Exception ex) {
            log.LogDebug(ex, "skip locale of {Zip}", zip);
        }
    }

    [GeneratedRegex(@"__(\d+)__|__(ITEM|ENTITY|FLUID|TILE|TECHNOLOGY|RECIPE)__(.+?)__")]
    private static partial Regex Parameter();

    // Farben, Schrift und Bilder; der Text dazwischen bleibt.
    [GeneratedRegex(@"\[/?[a-z-]+(=[^\]]*)?\]")]
    private static partial Regex Tags();

    [GeneratedRegex(@"^(.+)-(\d+)$")]
    private static partial Regex Level();
}

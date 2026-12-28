using System.Text.Json;

namespace Fdash.Collector;

/// <summary>Welche Mods im Mod-Ordner liegen, als Zip oder entpackt.</summary>
internal static class ModFolder {
    public static string? Expand(string? path) => string.IsNullOrWhiteSpace(path) ? path : Environment.ExpandEnvironmentVariables(path);

    /// <summary>Je eingeschaltetem Mod die neueste Fassung. Ohne mod-list.json gelten alle als eingeschaltet.</summary>
    public static IEnumerable<string> Active(string folder) {
        Dictionary<string, string> found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach(string dir in Directory.EnumerateDirectories(folder)) Register(found, StripVersion(Path.GetFileName(dir)), dir);
        foreach(string zip in Directory.EnumerateFiles(folder, "*.zip")) Register(found, StripVersion(Path.GetFileNameWithoutExtension(zip)), zip);
        HashSet<string> off = disabled(Path.Combine(folder, "mod-list.json"));
        return found.Where(m => !off.Contains(m.Key)).OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase).Select(m => m.Value).ToList();
    }

    private static HashSet<string> disabled(string list) {
        HashSet<string> off = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if(!File.Exists(list)) return off;
        using(JsonDocument doc = JsonDocument.Parse(File.ReadAllText(list))) {
            foreach(JsonElement m in doc.RootElement.GetProperty("mods").EnumerateArray()) {
                if(!m.GetProperty("enabled").GetBoolean()) off.Add(m.GetProperty("name").GetString()!);
            }
        }
        return off;
    }

    // Bei mehreren Versionen desselben Mods (flib_0.15.0 + flib_0.16.5) gewinnt
    // die hoechste — Factorio laedt ebenfalls nur die neueste.
    public static void Register(Dictionary<string, string> map, string name, string path) {
        if(!map.TryGetValue(name, out string? existing) || compare(versionOf(path), versionOf(existing)) > 0) map[name] = path;
    }

    public static string StripVersion(string name) {
        int i = name.LastIndexOf('_');
        return i > 0 && i + 1 < name.Length && char.IsDigit(name[i + 1]) ? name[..i] : name;
    }

    private static string versionOf(string path) {
        // Ein Ordner "flib_0.16.5" hat keine Endung, die man abschneiden duerfte.
        string name = Path.GetFileName(path);
        if(name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        int i = name.LastIndexOf('_');
        return i > 0 ? name[(i + 1)..] : "";
    }

    private static int compare(string a, string b) {
        string[] pa = a.Split('.'), pb = b.Split('.');
        for(int i = 0; i < Math.Max(pa.Length, pb.Length); i++) {
            int va = i < pa.Length && int.TryParse(pa[i], out int x) ? x : 0;
            int vb = i < pb.Length && int.TryParse(pb[i], out int y) ? y : 0;
            if(va != vb) return va.CompareTo(vb);
        }
        return 0;
    }
}

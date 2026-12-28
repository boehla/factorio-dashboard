using System.Text.Json;

namespace Fdash.Collector;

/// <summary>Ein Text, wie ihn das Spiel zusammensetzt: entweder fertig oder ein Schluessel mit Parametern.</summary>
/// <param name="Text">Der fertige Text oder der Schluessel, wenn <paramref name="Parts"/> gesetzt ist.</param>
public sealed record GameText(string Text, IReadOnlyList<GameText>? Parts) {
    public static GameText Key(string key) => new GameText(key, new List<GameText>());

    /// <summary>Das erste, was sich ganz uebersetzen laesst.</summary>
    public static GameText FirstOf(params GameText[] choices) => new GameText("?", choices);
}

/// <summary>
/// Liest aus einem <c>data-raw-dump.json</c>, wie das Spiel seine Prototypen nennt. Nur was dort ausdruecklich steht;
/// alles andere heisst nach dem Schluessel <c>item-name.NAME</c>.
/// </summary>
public sealed class DataRawNames {
    // Haben eigene Namen, die man sonst fuer ein Gebaeude hielte.
    private static readonly HashSet<string> others = new HashSet<string>(StringComparer.Ordinal) {
        "noise-expression", "noise-function", "item-group", "item-subgroup", "tile", "virtual-signal", "recipe-category", "damage-type", "achievement",
        "shortcut", "custom-input", "tips-and-tricks-item", "tips-and-tricks-item-category", "ammo-category", "fuel-category", "resource-category", "module-category"
    };

    /// <summary>Art (item, fluid, recipe, technology, entity) und Name.</summary>
    public Dictionary<(string Kind, string Name), GameText> Names { get; } = new Dictionary<(string, string), GameText>();
    /// <summary>Item -&gt; Gebaeude, das es hinstellt.</summary>
    public Dictionary<string, string> Places { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public static DataRawNames Parse(string path) {
        DataRawNames result = new DataRawNames();
        using(FileStream fs = File.OpenRead(path)) result.read(fs);
        return result;
    }

    private void read(Stream source) {
        int depth = 0;
        string kind = "", proto = "", field = "";
        // Der Name, der gerade gelesen wird: offene Listen von aussen nach innen.
        Stack<List<GameText>> open = new Stack<List<GameText>>();
        byte[] buffer = new byte[128 * 1024];
        int used = 0;
        bool final = false;
        JsonReaderState state = default;
        while(!final) {
            int count = source.Read(buffer, used, buffer.Length - used);
            used += count;
            final = count == 0;
            Utf8JsonReader reader = new Utf8JsonReader(buffer.AsSpan(0, used), final, state);
            while(reader.Read()) {
                switch(reader.TokenType) {
                    case JsonTokenType.StartArray:
                        if(open.Count > 0 || depth == 3 && field == "localised_name") open.Push(new List<GameText>());
                        depth++;
                        break;
                    case JsonTokenType.StartObject:
                        depth++;
                        break;
                    case JsonTokenType.EndArray:
                        depth--;
                        if(open.Count == 0) break;
                        List<GameText> done = open.Pop();
                        GameText text = done.Count == 0 ? new GameText("", null) : new GameText(done[0].Text, done.Skip(1).ToList());
                        if(open.Count > 0) open.Peek().Add(text);
                        else keep(kind, proto, text);
                        break;
                    case JsonTokenType.EndObject:
                        depth--;
                        break;
                    case JsonTokenType.PropertyName:
                        if(depth == 1) kind = reader.GetString()!;
                        else if(depth == 2) proto = reader.GetString()!;
                        else if(depth == 3) field = reader.GetString()!;
                        break;
                    case JsonTokenType.String:
                        if(open.Count > 0) open.Peek().Add(new GameText(reader.GetString()!, null));
                        else if(depth == 3 && field == "localised_name") keep(kind, proto, new GameText(reader.GetString()!, null));
                        else if(depth == 3 && field == "place_result") Places.TryAdd(proto, reader.GetString()!);
                        break;
                    case JsonTokenType.Number:
                        if(open.Count > 0) open.Peek().Add(new GameText(System.Text.Encoding.UTF8.GetString(reader.ValueSpan), null));
                        break;
                }
            }
            state = reader.CurrentState;
            int consumed = (int)reader.BytesConsumed;
            used -= consumed;
            if(used > 0) Buffer.BlockCopy(buffer, consumed, buffer, 0, used);
            if(used == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
        }
    }

    private void keep(string type, string name, GameText text) {
        if(others.Contains(type)) return;
        string kind = type is "fluid" or "recipe" or "technology" ? type : DataRawIcons.IsItem(type) ? "item" : "entity";
        Names.TryAdd((kind, name), text);
    }
}

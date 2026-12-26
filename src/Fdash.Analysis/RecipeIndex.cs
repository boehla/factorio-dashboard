using Fdash.Core;

namespace Fdash.Analysis;

/// <summary>
/// Rezepte nach Produkt, mit der Einteilung, die ein Planer braucht: welches ist
/// das uebliche Rezept, und welche sind gar keine Herstellung.
///
/// Auf Pyanodons entfaellt ueber die Haelfte der knapp 13.000 Rezepte auf
/// Recycling, Verbrennung und Fass-Umfuellung. Wer nach "woraus wird X gemacht"
/// fragt, will die nicht zwischen den echten Rezepten suchen.
/// </summary>
public sealed class RecipeIndex {
    /// <summary>Kategorien, die ein Item loswerden oder umfuellen statt es herzustellen.</summary>
    private static readonly HashSet<string> disposalCategories = new HashSet<string>(StringComparer.Ordinal) {
        "recycling", "recycling-or-hand-crafting", "compost",
        "py-incineration", "py-barreling", "py-unbarreling", "py-runoff", "py-venting"
    };

    private static readonly List<RecipeProto> none = new List<RecipeProto>();

    private readonly Dictionary<string, List<RecipeProto>> producedBy
        = new Dictionary<string, List<RecipeProto>>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, RecipeProto> Recipes { get; }

    public RecipeIndex(IReadOnlyDictionary<string, RecipeProto> recipes) {
        Recipes = recipes;
        foreach(RecipeProto r in recipes.Values) {
            foreach(RecipeIo p in r.Products) {
                if(!producedBy.TryGetValue(p.Name, out List<RecipeProto>? list)) {
                    list = new List<RecipeProto>();
                    producedBy[p.Name] = list;
                }
                if(!list.Contains(r)) list.Add(r);
            }
        }
        foreach(List<RecipeProto> list in producedBy.Values) {
            list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        }
    }

    /// <summary>Alle Items und Fluide, die in irgendeinem Rezept als Produkt stehen.</summary>
    public IEnumerable<string> Products => producedBy.Keys;

    public IReadOnlyList<RecipeProto> ProducedBy(string item) =>
        producedBy.TryGetValue(item, out List<RecipeProto>? list) ? list : none;

    /// <summary>Recycling, Entsorgung, Fass leeren — kein Weg, ein Item herzustellen.</summary>
    public static bool IsDisposal(RecipeProto r) {
        foreach(string c in r.Categories) {
            if(disposalCategories.Contains(c)) return true;
        }
        if(r.Category != null && disposalCategories.Contains(r.Category)) return true;
        return r.Name.StartsWith("empty-", StringComparison.Ordinal)
            && r.Name.EndsWith("-barrel", StringComparison.Ordinal);
    }

    /// <summary>
    /// Was pro Craft wirklich uebrig bleibt. Ein Katalysator steht auf beiden
    /// Seiten des Rezepts; ihn als Ausbeute zu zaehlen, ergaebe Item aus nichts.
    /// </summary>
    public static double NetOutput(RecipeProto r, string item) {
        double net = 0;
        foreach(RecipeIo p in r.Products) if(p.Name == item) net += p.Amount;
        foreach(RecipeIo i in r.Ingredients) if(i.Name == item) net -= i.Amount;
        return net;
    }

    /// <summary>Ob das Rezept fuer dieses Item da ist oder es nur nebenbei abwirft.</summary>
    public static bool IsMainProduct(RecipeProto r, string item) {
        if(r.Name == item) return true;
        if(r.MainProduct != null) return r.MainProduct == item;
        return r.Products.Count > 0 && r.Products[0].Name == item;
    }

    /// <summary>
    /// Das "normale" Rezept eines Items. Factorio kennt den Begriff nicht, aber
    /// die Konvention ist eindeutig: es heisst wie das Item. Fehlt so eines,
    /// gilt das einzige Rezept, das das Item als Hauptprodukt hat; bei mehreren
    /// gibt es keinen Standard, dann null.
    /// </summary>
    public RecipeProto? StandardOf(string item) {
        RecipeProto? only = null;
        int count = 0;
        foreach(RecipeProto r in ProducedBy(item)) {
            if(IsDisposal(r) || r.Hidden || NetOutput(r, item) <= 0) continue;
            if(r.Name == item) return r;
            if(!IsMainProduct(r, item)) continue;
            only = r;
            count++;
        }
        return count == 1 ? only : null;
    }
}

using System.Text.Json;
using Fdash.Core;

namespace Fdash.Analysis;

/// <summary>Wie weit ein Rezept von der Fabrik entfernt ist.</summary>
public enum RecipeTier {
    /// <summary>Im Spiel freigeschaltet, sofort baubar.</summary>
    Available,
    /// <summary>Mit den Science Packs erforschbar, die es schon gibt.</summary>
    Researchable,
    /// <summary>Braucht erst ein spaeteres Science Pack.</summary>
    OutOfReach,
    /// <summary>Keine Technologie fuehrt hin, oder ein Skript hat es abgeschaltet
    /// (z. B. eine nicht gewaehlte T.U.R.D.-Variante).</summary>
    Locked
}

/// <summary>
/// Beantwortet "koennen wir das schon bauen, und wenn nein, was fehlt".
///
/// Massgeblich ist <c>recipe_state</c> aus dem Mod (ab 0.4.0): dort steht, was
/// abweichend von der Forschung an- oder abgeschaltet ist. Fehlt der Job, wird
/// aus den Technologien hergeleitet; dann sind Rezepte ganz ohne Technologie
/// unsicher und gelten nur als baubar, wenn sie das Standardrezept ihres
/// Produkts sind oder bereits in einer Maschine laufen.
/// </summary>
public sealed class RecipeAvailability {
    private readonly RecipeIndex index;
    private readonly IReadOnlyDictionary<string, TechProto> techs;
    private readonly IReadOnlyDictionary<string, List<string>> unlockedBy;
    private readonly TechGraph graph;
    private readonly Func<string, int> machinesOf;
    private readonly HashSet<string> extra;
    private readonly HashSet<string> locked;
    private readonly HashSet<string> packs = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> reachable = new Dictionary<string, bool>(StringComparer.Ordinal);
    private readonly Dictionary<string, RecipeTier> tiers = new Dictionary<string, RecipeTier>(StringComparer.Ordinal);

    /// <summary>True, wenn der Mod die Freischaltung meldet; false heisst hergeleitet.</summary>
    public bool Exact { get; }

    public RecipeAvailability(RecipeIndex index, IReadOnlyDictionary<string, TechProto> technologies,
            IReadOnlyDictionary<string, List<string>> unlockedBy, TechGraph graph,
            JsonElement recipeState, Func<string, int> machinesOf) {
        this.index = index;
        this.unlockedBy = unlockedBy;
        this.graph = graph;
        this.machinesOf = machinesOf;
        techs = technologies;
        Exact = recipeState.ValueKind == JsonValueKind.Object;
        extra = new HashSet<string>(Json.StrList(recipeState, "extra"), StringComparer.Ordinal);
        locked = new HashSet<string>(Json.StrList(recipeState, "locked"), StringComparer.Ordinal);

        // Vorhanden ist ein Pack, wenn damit schon geforscht wurde oder wenn sich
        // sein Rezept bauen laesst — das zweite zaehlt direkt nach der Freischaltung.
        foreach(TechProto t in techs.Values) {
            bool done = graph.IsResearched(t.Name);
            foreach(RecipeIo p in t.Packs) {
                if(done || (index.Recipes.TryGetValue(p.Name, out RecipeProto? r) && enabled(r))) packs.Add(p.Name);
            }
        }
    }

    public RecipeTier TierOf(RecipeProto recipe) {
        if(tiers.TryGetValue(recipe.Name, out RecipeTier known)) return known;
        RecipeTier tier = compute(recipe);
        tiers[recipe.Name] = tier;
        return tier;
    }

    /// <summary>
    /// Die Technologien, die bis zu diesem Rezept noch fehlen, in
    /// Forschungsreihenfolge. Schalten es mehrere frei, zaehlt der kuerzeste Weg.
    /// </summary>
    public List<string> MissingTechs(string recipe) {
        List<string> best = new List<string>();
        if(!unlockedBy.TryGetValue(recipe, out List<string>? list)) return best;
        bool first = true;
        foreach(string tech in list) {
            List<string> path = graph.ResearchPath(tech);
            if(!first && path.Count >= best.Count) continue;
            best = path;
            first = false;
        }
        return best;
    }

    private RecipeTier compute(RecipeProto recipe) {
        if(enabled(recipe)) return RecipeTier.Available;
        if(recipe.Hidden || locked.Contains(recipe.Name)) return RecipeTier.Locked;
        if(!unlockedBy.TryGetValue(recipe.Name, out List<string>? list) || list.Count == 0) return RecipeTier.Locked;
        foreach(string tech in list) {
            if(isReachable(tech)) return RecipeTier.Researchable;
        }
        return RecipeTier.OutOfReach;
    }

    private bool enabled(RecipeProto recipe) {
        if(machinesOf(recipe.Name) > 0) return true;
        // Versteckte Rezepte lassen sich im Spiel nicht auswaehlen, und der Mod
        // meldet sie nicht. Was davon von selbst laeuft, zeigen die Maschinen.
        if(recipe.Hidden) return false;
        if(locked.Contains(recipe.Name)) return false;
        if(extra.Contains(recipe.Name)) return true;
        if(unlockedBy.TryGetValue(recipe.Name, out List<string>? list) && list.Count > 0) {
            foreach(string tech in list) {
                if(graph.IsResearched(tech)) return true;
            }
            return false;
        }
        if(Exact) return false;
        if(RecipeIndex.IsDisposal(recipe)) return true;
        foreach(RecipeIo p in recipe.Products) {
            if(index.StandardOf(p.Name)?.Name == recipe.Name) return true;
        }
        return false;
    }

    private bool isReachable(string tech) {
        if(reachable.TryGetValue(tech, out bool known)) return known;
        if(graph.IsResearched(tech)) {
            reachable[tech] = true;
            return true;
        }
        if(!techs.TryGetValue(tech, out TechProto? t)) return false;
        // Vorbelegt, damit ein Zyklus im Baum hier endet statt im Stack Overflow.
        reachable[tech] = false;
        foreach(RecipeIo p in t.Packs) {
            if(!packs.Contains(p.Name)) return false;
        }
        foreach(string pre in t.Prerequisites) {
            if(!isReachable(pre)) return false;
        }
        reachable[tech] = true;
        return true;
    }
}

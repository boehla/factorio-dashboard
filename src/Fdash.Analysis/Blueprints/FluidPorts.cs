using Fdash.Core;

namespace Fdash.Analysis.Blueprints;

/// <summary>
/// Ein Rohranschluss einer gestellten Maschine, relativ zu ihrer Mitte. Das Rohr
/// gehoert auf X/Y; dort muss es Richtung Maschine offen sein, also gegen
/// <see cref="Direction"/>.
/// </summary>
public sealed record FluidPort {
    /// <summary>Mitte des Tiles ausserhalb, auf dem das Rohr liegt.</summary>
    public double X { get; init; }
    public double Y { get; init; }
    /// <summary>0 Nord, 4 Ost, 8 Sued, 12 West — von der Maschine weg.</summary>
    public int Direction { get; init; }
    /// <summary>input | output | input-output, aus Sicht der Maschine.</summary>
    public string Flow { get; init; } = FluidBoxProto.Both;
    /// <summary>Index in <see cref="CrafterProto.FluidBoxes"/>.</summary>
    public int Box { get; init; }
    /// <summary>Womit sich der Anschluss verbindet; "default" = normales Rohr.</summary>
    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Ein Fluid und die Anschluesse, an denen es haengt. Jeder davon genuegt; liegt
/// an einem anderen ein Rohr, fuehrt es dasselbe Fluid.
/// </summary>
public sealed record FluidPortGroup {
    /// <summary>Zutat oder Produkt des Rezepts, null bei der Energiequelle.</summary>
    public RecipeIo? Io { get; init; }
    /// <summary>Fluidname, null wenn die Energiequelle jeden Brennstoff nimmt.</summary>
    public string? Fluid { get; init; }
    /// <summary>Indizes in <see cref="CrafterProto.FluidBoxes"/>; mehrere sind im Spiel zu einer verschmolzen.</summary>
    public IReadOnlyList<int> Boxes { get; init; } = Array.Empty<int>();
    public IReadOnlyList<FluidPort> Ports { get; init; } = Array.Empty<FluidPort>();
}

/// <summary>Alle Anschluesse einer Maschine fuer ein Rezept und eine Lage.</summary>
public sealed record FluidPortPlan {
    /// <summary>Fluid-Zutaten in Rezeptreihenfolge.</summary>
    public List<FluidPortGroup> Inputs { get; init; } = new();
    /// <summary>Fluid-Produkte in Rezeptreihenfolge.</summary>
    public List<FluidPortGroup> Outputs { get; init; } = new();
    /// <summary>Fluidboxen der Energiequelle: immer da, unabhaengig vom Rezept.</summary>
    public List<FluidPortGroup> Energy { get; init; } = new();
    /// <summary>Anschluesse von Boxen, die dieses Rezept nicht belegt.</summary>
    public List<FluidPort> Unused { get; init; } = new();
}

/// <summary>
/// Welches Fluid eines Rezepts an welchem Rohranschluss einer Maschine haengt.
/// </summary>
public static class FluidPorts {
    /// <summary>
    /// Anschluesse fuer ein Rezept, oder null, wenn die Maschine es nicht annimmt.
    /// </summary>
    /// <param name="direction">Gebaeuderichtung 0, 4, 8 oder 12.</param>
    /// <param name="mirror">Blueprint-Feld <c>mirror</c>.</param>
    public static FluidPortPlan? For(CrafterProto crafter, RecipeProto recipe, int direction = 0, bool mirror = false) {
        if(!accepts(crafter, recipe)) return null;
        // Das Spiel stellt solche Gebaeude immer nach Norden, spiegeln laesst sich auch das.
        if(!crafter.Rotatable) direction = 0;

        FluidPortPlan plan = new FluidPortPlan();
        HashSet<int> used = new HashSet<int>();
        if(!assign(crafter, recipe.Ingredients, FluidBoxProto.Input, plan.Inputs)) return null;
        if(!assign(crafter, recipe.Products, FluidBoxProto.Output, plan.Outputs)) return null;

        for(int i = 0; i < crafter.FluidBoxes.Count; i++) {
            if(crafter.FluidBoxes[i].Energy) {
                plan.Energy.Add(new FluidPortGroup { Fluid = crafter.FluidBoxes[i].Filter, Boxes = new[] { i } });
            }
        }

        foreach(List<FluidPortGroup> groups in new[] { plan.Inputs, plan.Outputs, plan.Energy }) {
            for(int g = 0; g < groups.Count; g++) {
                used.UnionWith(groups[g].Boxes);
                groups[g] = groups[g] with {
                    Ports = groups[g].Boxes.SelectMany(b => ports(crafter, b, direction, mirror)).ToList()
                };
            }
        }
        for(int i = 0; i < crafter.FluidBoxes.Count; i++) {
            if(!used.Contains(i)) plan.Unused.AddRange(ports(crafter, i, direction, mirror));
        }
        return plan;
    }

    /// <summary>Grundflaeche der gestellten Maschine: eine Vierteldrehung tauscht Breite und Hoehe.</summary>
    public static (int Width, int Height) Size(CrafterProto crafter, int direction) =>
        direction % 8 == 0 ? (crafter.Width, crafter.Height) : (crafter.Height, crafter.Width);

    /// <summary>
    /// Bringt einen Punkt relativ zur Gebaeudemitte aus der Lage "Nord" in die
    /// gewuenschte. Gespiegelt wird zuerst, an der Achse, in die das Gebaeude zeigt.
    /// </summary>
    public static (double X, double Y) Place(double x, double y, int direction, bool mirror = false) {
        if(mirror) x = -x;
        for(int i = 0; i < turns(direction); i++) (x, y) = (-y, x);
        // -0 waere derselbe Punkt, steht aber anders im Blueprint-JSON.
        return (x + 0.0, y + 0.0);
    }

    /// <summary>Wie <see cref="Place"/>, fuer eine Richtung.</summary>
    public static int Turn(int side, int direction, bool mirror = false) {
        if(mirror) side = (16 - side) % 16;
        return (side + turns(direction) * 4) % 16;
    }

    private static int turns(int direction) => ((direction / 4) % 4 + 4) % 4;

    private static bool accepts(CrafterProto crafter, RecipeProto recipe) {
        if(crafter.FixedRecipe != null && crafter.FixedRecipe != recipe.Name) return false;
        if(!recipe.Categories.Any(c => crafter.Categories.Contains(c))) return false;
        if(recipe.Ingredients.Count(i => i.Type != "fluid") > (crafter.MaxItemIngredients ?? int.MaxValue)) return false;
        return recipe.Products.Count(i => i.Type != "fluid") <= (crafter.MaxItemProducts ?? int.MaxValue);
    }

    /// <summary>
    /// Verteilt die Fluids einer Rezeptseite auf die Fluidboxen dieser Seite.
    ///
    /// Mit fluidbox_index bekommt jedes Fluid genau seine Box, die uebrigen gibt es
    /// dann nicht. Ohne Index bleibt keine uebrig: das Spiel teilt die Boxen der
    /// Reihe nach in gleich grosse Gruppen, eine je Fluid, und verschmilzt jede
    /// Gruppe zu einer Box. Geht es nicht auf, bekommen die ersten Fluids eine mehr
    /// (5 Boxen, 3 Fluids: 2, 2, 1). Die Filter der Boxen zaehlen dabei nicht.
    /// </summary>
    private static bool assign(CrafterProto crafter, List<RecipeIo> list, string kind, List<FluidPortGroup> groups) {
        List<int> boxes = new List<int>();
        for(int i = 0; i < crafter.FluidBoxes.Count; i++) {
            if(crafter.FluidBoxes[i].Kind == kind && !crafter.FluidBoxes[i].Energy) boxes.Add(i);
        }
        List<RecipeIo> fluids = list.Where(i => i.Type == "fluid").ToList();
        if(fluids.Count > boxes.Count) return false;

        // Rezepte mit Index nur bei einem Teil der Fluids gibt es bisher nicht;
        // die ohne Index teilen sich dann, was uebrig ist.
        HashSet<int> taken = new HashSet<int>();
        foreach(RecipeIo io in fluids) {
            if(io.FluidBoxIndex is not int index) continue;
            if(index < 1 || index > boxes.Count) return false;
            taken.Add(boxes[index - 1]);
            foreach(int extra in extras(io, boxes)) taken.Add(extra);
        }
        List<int> free = boxes.Where(b => !taken.Contains(b)).ToList();
        int open = fluids.Count(i => i.FluidBoxIndex == null);
        if(open > free.Count) return false;

        int next = 0, seen = 0;
        foreach(RecipeIo io in fluids) {
            List<int> own;
            if(io.FluidBoxIndex is int index) {
                own = new List<int> { boxes[index - 1] };
                own.AddRange(extras(io, boxes));
            } else {
                int size = free.Count / open + (seen < free.Count % open ? 1 : 0);
                own = free.GetRange(next, size);
                next += size;
                seen++;
            }
            groups.Add(new FluidPortGroup { Io = io, Fluid = io.Name, Boxes = own });
        }
        return true;
    }

    /// <summary>Zusatzboxen eines Fluids; Nummern, die die Maschine nicht hat, uebergeht das Spiel.</summary>
    private static IEnumerable<int> extras(RecipeIo io, List<int> boxes) =>
        (io.ExtraFluidBoxes ?? new List<int>()).Where(i => i >= 1 && i <= boxes.Count && i != io.FluidBoxIndex)
            .Select(i => boxes[i - 1]);

    private static IEnumerable<FluidPort> ports(CrafterProto crafter, int box, int direction, bool mirror) {
        FluidBoxProto proto = crafter.FluidBoxes[box];
        foreach(FluidConnectionProto c in proto.Connections) {
            // Verbindet sich nur per Skript, da gehoert kein Rohr hin.
            if(c.Linked) continue;
            int side = Turn(c.Direction, direction, mirror);
            (double x, double y) = Place(c.X, c.Y, direction, mirror);
            yield return new FluidPort {
                X = x + (side == 4 ? 1 : side == 12 ? -1 : 0),
                Y = y + (side == 8 ? 1 : side == 0 ? -1 : 0),
                Direction = side,
                Flow = c.Flow,
                Box = box,
                Categories = proto.Categories
            };
        }
    }
}

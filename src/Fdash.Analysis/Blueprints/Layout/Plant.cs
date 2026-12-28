using System.Text.Json.Nodes;

namespace Fdash.Analysis.Blueprints.Layout;

/// <summary>Ein Fluid einer <see cref="Plant"/> und die Stellen, von denen eine angeschlossen werden muss.</summary>
/// <param name="At">Das Tile vor dem Anschluss und die Richtung von der Anlage weg.</param>
internal sealed record PlantPipe(string Fluid, bool Output, IReadOnlyList<Crossing> At);

/// <summary>Ein Belt einer <see cref="Plant"/>.</summary>
/// <param name="In">Erstes Tile und Laufrichtung, null wenn der Belt in der Anlage beginnt.</param>
/// <param name="Out">Das Tile hinter dem letzten und die Laufrichtung.</param>
internal sealed record PlantBelt(string Item, Crossing? In, Crossing Out);

/// <summary>
/// Eine kleine Anlage, die eine Ware vor Ort herstellt, etwa eine Pumpe fuer Wasser. Sie steht irgendwo im Block,
/// wo Platz ist; Koordinaten relativ zur linken oberen Ecke.
/// </summary>
/// <param name="Closed">Anschluesse, an denen kein Rohr vorbeilaufen darf.</param>
/// <param name="Poles">Masten, die untereinander schon verbunden sind.</param>
internal sealed record Plant(int Width, int Height, IReadOnlyList<LayoutEntity> Entities, IReadOnlyList<Tile> Tiles,
    IReadOnlyList<PlantPipe> Pipes, IReadOnlyList<Crossing> Closed, IReadOnlyList<PlantBelt> Belts, IReadOnlyList<Tile> Poles);

/// <summary>Mehrere gleiche Anlagen.</summary>
/// <param name="Shapes">Die Anlage in verschiedenen Lagen, eine davon wird gebaut.</param>
internal sealed record PlantOrder(string Ware, IReadOnlyList<Plant> Shapes, int Count, int Index = 0);

/// <summary>Eine Maschine fuer eine <see cref="Plant"/> in allen Lagen.</summary>
internal sealed record PlantMachine(string Building, string? Recipe, JsonObject? Extra, IReadOnlyList<MachineView> Views);

/// <summary>Zeichnet Anlagen aus einzelnen Maschinen. Erst in beliebigen Koordinaten, <see cref="Finish"/> schiebt sie zurecht.</summary>
internal sealed class PlantSketch {
    private readonly LayoutParts parts;
    private readonly List<LayoutEntity> entities = new List<LayoutEntity>();
    private readonly HashSet<Tile> tiles = new HashSet<Tile>();
    private readonly List<PlantPipe> pipes = new List<PlantPipe>();
    private readonly List<Crossing> closed = new List<Crossing>();
    private readonly List<PlantBelt> belts = new List<PlantBelt>();
    private readonly List<Tile> poles = new List<Tile>();

    private PlantSketch(LayoutParts parts) {
        this.parts = parts;
    }

    /// <summary>Eine einzelne Maschine mit einem Mast daneben, fuer Rezepte nur mit Fluids.</summary>
    public static List<Plant> Alone(LayoutParts parts, PlantMachine machine) {
        List<Plant> list = new List<Plant>();
        foreach(MachineView view in machine.Views) {
            PlantSketch s = new PlantSketch(parts);
            s.machine(machine, view, default);
            // Der Mast kommt an eine Ecke, wo er keinem Anschluss im Weg steht.
            HashSet<Tile> ports = view.Ports.Select(p => new Tile(p.X, p.Y)).ToHashSet();
            Tile? pole = null;
            foreach(Tile t in new[] { new Tile(-1, 0), new Tile(-1, view.Height - 1), new Tile(view.Width, 0), new Tile(view.Width, view.Height - 1),
                new Tile(0, -1), new Tile(view.Width - 1, -1), new Tile(0, view.Height), new Tile(view.Width - 1, view.Height) }) {
                if(ports.Contains(t) || Enumerable.Range(0, 4).Any(d => ports.Contains(t.Step(d)))) continue;
                pole = t;
                break;
            }
            if(pole == null) continue;
            s.pole(pole.Value);
            Plant? plant = s.Finish();
            if(plant != null) list.Add(plant);
        }
        return list;
    }

    /// <summary>
    /// Zwei Maschinen, zwischen denen Inserter eine Ware direkt weiterreichen. <paramref name="hands"/> Inserter der
    /// Art <paramref name="inserter"/> stehen dazwischen.
    /// </summary>
    public static List<Plant> Pair(LayoutParts parts, PlantMachine from, PlantMachine to, string inserter, int hands) {
        List<Plant> list = new List<Plant>();
        for(int dir = 0; dir < 4; dir++) {
            Plant? best = null;
            int most = -1;
            foreach(MachineView a in from.Views) {
                foreach(MachineView b in to.Views) {
                    // Nebeneinander, mit einer Reihe Inserter dazwischen; die Kanten liegen buendig.
                    Tile second = dir switch {
                        Dir.North => new Tile(0, -1 - b.Height),
                        Dir.South => new Tile(0, a.Height + 1),
                        Dir.East => new Tile(a.Width + 1, 0),
                        _ => new Tile(-1 - b.Width, 0)
                    };
                    bool across = !Dir.Horizontal(dir);
                    int side = across ? Math.Min(a.Width, b.Width) : Math.Min(a.Height, b.Height);
                    if(side < hands + 1) continue;
                    PlantSketch s = new PlantSketch(parts);
                    s.machine(from, a, default);
                    s.machine(to, b, second);
                    int gap = dir switch { Dir.North or Dir.West => -1, Dir.South => a.Height, _ => a.Width };
                    Tile at(int i) => across ? new Tile(i, gap) : new Tile(gap, i);
                    int pole = side / 2, placed = 0;
                    for(int i = 0; i < side && placed < hands; i++) {
                        if(i == pole) continue;
                        s.inserter(at(i), dir, inserter);
                        placed++;
                    }
                    s.pole(at(pole));
                    for(int i = 0; i < side; i++) s.tiles.Add(at(i));
                    Plant? plant = s.Finish();
                    if(plant == null) continue;
                    int open = plant.Pipes.Sum(p => p.At.Count);
                    if(open <= most) continue;
                    (best, most) = (plant, open);
                }
            }
            if(best != null) list.Add(best);
        }
        return list;
    }

    /// <summary>
    /// Zwei Reihen Maschinen mit Belts dazwischen: auf einem kommt die Zutat vorbei und faehrt weiter, soweit sie
    /// niemand braucht, auf dem anderen geht das Erzeugnis hinaus.
    /// </summary>
    /// <param name="input">Null, wenn das Rezept nur Fluids braucht.</param>
    /// <param name="hand">Inserter, die das Erzeugnis auf den Belt legen; mit Zutat stehen dort immer die einfachen.</param>
    /// <param name="hands">So viele davon je Maschine.</param>
    public static List<Plant> Bank(LayoutParts parts, PlantMachine machine, int count, string? input, string output, string hand, int hands) {
        List<Plant> list = new List<Plant>();
        for(int along = 0; along < 4; along++) {
            foreach(bool same in input == null ? new[] { true } : new[] { true, false }) {
                Plant? best = null;
                int most = -1;
                foreach(MachineView near in machine.Views) {
                    foreach(MachineView far in machine.Views) {
                        Plant? plant = bank(parts, machine, near, far, count, input, output, along, same, hand, hands);
                        if(plant == null) continue;
                        int open = plant.Pipes.Sum(p => p.At.Count);
                        if(open <= most) continue;
                        (best, most) = (plant, open);
                    }
                }
                if(best != null) list.Add(best);
            }
        }
        return list;
    }

    private static Plant? bank(LayoutParts parts, PlantMachine machine, MachineView near, MachineView far, int count, string? input, string output, int along, bool same, string hand, int hands) {
        // u laeuft mit dem Belt, v quer dazu nach rechts.
        int across = Dir.Right(along);
        int length = Dir.Horizontal(along) ? near.Width : near.Height;
        if(length != (Dir.Horizontal(along) ? far.Width : far.Height) || length < hands + 2) return null;
        PlantSketch s = new PlantSketch(parts);
        Tile at(int u, int v) => default(Tile).Step(along, u).Step(across, v);
        int lanes = input == null ? 1 : 2, columns = (count + 1) / 2;
        for(int i = 0; i < count; i++) {
            bool left = i % 2 == 0;
            MachineView view = left ? near : far;
            int depth = Dir.Horizontal(along) ? view.Height : view.Width, u = i / 2 * length;
            // Zeile der Inserter, und in welche Richtung es zur Maschine geht.
            int row = left ? -1 : lanes, outward = left ? Dir.Opposite(across) : across;
            Tile a = at(u, left ? row - depth : row + 1), b = at(u + length - 1, left ? row - 1 : row + depth);
            s.machine(machine, view, new Tile(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), i);
            // Der Belt mit der Zutat ist 0, der mit dem Erzeugnis der letzte.
            if(input != null) s.inserter(at(u, row), outward, (left ? parts.Inserter : parts.LongInserter).Name);
            for(int h = 1; h <= hands; h++) s.inserter(at(u + h, row), Dir.Opposite(outward), left && lanes == 2 ? parts.LongInserter.Name : hand);
            for(int p = u + hands + 1; p < u + length; p += (int)parts.PoleReach) s.pole(at(p, row));
        }
        int end = columns * length;
        if(input != null) s.belt(input, u => at(u, 0), end, along, true);
        if(same) s.belt(output, u => at(u, lanes - 1), end, along, false);
        else s.belt(output, u => at(end - 1 - u, lanes - 1), end, Dir.Opposite(along), false);
        return s.Finish();
    }

    /// <param name="number">Maschinen mit derselben Nummer stehen nur zusammen.</param>
    private void machine(PlantMachine m, MachineView view, Tile corner, int number = 0) {
        JsonObject extra = m.Extra?.DeepClone().AsObject() ?? new JsonObject();
        if(m.Recipe != null) extra["recipe"] = m.Recipe;
        if(view.Mirror) extra["mirror"] = true;
        entities.Add(new LayoutEntity(m.Building, corner.X + view.Width / 2.0, corner.Y + view.Height / 2.0, view.Direction * 4, extra,
            new MachineSlot(null, number, view.Width, view.Height)));
        for(int x = 0; x < view.Width; x++) for(int y = 0; y < view.Height; y++) tiles.Add(new Tile(corner.X + x, corner.Y + y));
        foreach(IGrouping<(int Group, string? Fluid, bool Output), MachinePort> g in view.Ports.GroupBy(p => (p.Group, p.Fluid, p.Output))) {
            List<Crossing> list = g.Select(p => new Crossing(new Tile(corner.X + p.X, corner.Y + p.Y), p.Dir)).ToList();
            if(g.Key.Fluid == null) closed.AddRange(list);
            else pipes.Add(new PlantPipe(g.Key.Fluid, g.Key.Output, list));
        }
    }

    /// <param name="dir">Wohin der Inserter die Ware bringt.</param>
    private void inserter(Tile at, int dir, string name) {
        // Im Blueprint zeigt ein Inserter dorthin, wo er greift.
        entities.Add(LayoutTools.Single(name, at, Dir.Opposite(dir)));
        tiles.Add(at);
    }

    private void pole(Tile at) {
        entities.Add(LayoutTools.Single(parts.Pole, at, 0));
        tiles.Add(at);
        poles.Add(at);
    }

    private void belt(string item, Func<int, Tile> at, int length, int dir, bool open) {
        for(int u = 0; u < length; u++) {
            entities.Add(LayoutTools.Single(parts.Belt, at(u), dir));
            tiles.Add(at(u));
        }
        belts.Add(new PlantBelt(item, open ? new Crossing(at(0), dir) : null, new Crossing(at(length - 1).Step(dir), dir)));
    }

    /// <summary>Null, wenn ein Fluid von aussen nicht erreichbar waere.</summary>
    public Plant? Finish() {
        List<PlantPipe> open = pipes.Select(p => p with { At = p.At.Where(c => !tiles.Contains(c.At)).ToList() }).ToList();
        if(open.Any(p => p.At.Count == 0)) return null;
        int left = tiles.Min(t => t.X), top = tiles.Min(t => t.Y);
        Tile move(Tile t) => new Tile(t.X - left, t.Y - top);
        Crossing shift(Crossing c) => c with { At = move(c.At) };
        return new Plant(tiles.Max(t => t.X) - left + 1, tiles.Max(t => t.Y) - top + 1,
            entities.Select(e => e with { X = e.X - left, Y = e.Y - top }).ToList(), tiles.Select(move).ToList(),
            open.Select(p => p with { At = p.At.Select(shift).ToList() }).ToList(),
            closed.Where(c => !tiles.Contains(c.At)).Select(shift).ToList(),
            belts.Select(b => new PlantBelt(b.Item, b.In == null ? null : shift(b.In.Value), shift(b.Out))).ToList(), poles.Select(move).ToList());
    }
}

using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Fdash.Analysis.Blueprints.Layout;

/// <summary>
/// Eine Art, die Maschinen eines Rezepts dicht zu stellen: Reihen Ruecken an Ruecken, jede zweite gespiegelt.
/// Zwischen zwei Reihen liegt abwechselnd ein Gang der Seite 0 und einer der Seite 1; beide Nachbarn benutzen
/// seine Belts und Rohre gemeinsam.
/// </summary>
internal sealed class RowPattern {
    public required LayoutRequest Step { get; init; }
    public required LinePlan Plan { get; init; }
    /// <summary>[0]: Seite 0 zeigt nach Norden, [1]: dieselbe Maschine mit Seite 0 nach Sueden.</summary>
    public required MachineView[] Views { get; init; }
    /// <summary>Anschlussgruppe -&gt; Seite, <see cref="Chain"/> wenn das Fluid durch die Maschinen der Reihe laeuft.</summary>
    public required IReadOnlyDictionary<int, int> SideOf { get; init; }
    /// <summary>Freie Tiles zwischen zwei Maschinen einer Reihe.</summary>
    public required int Gap { get; init; }

    public const int Chain = 2;

    public int Length => Views[0].Width;
    public int Depth => Views[0].Height;
    /// <summary>In den Gaengen dieser Seite stehen die Masten fuer die Maschinen.</summary>
    public int PowerSide => LinesAt(0) > 0 || LinesAt(1) == 0 && FluidsAt(0) >= FluidsAt(1) ? 0 : 1;
    public int LinesAt(int side) => Plan.Lines.Count(l => l.Side == side);
    public int FluidsAt(int side) => SideOf.Count(g => g.Value == side);
    public int Span(int machines) => machines * (Length + Gap) - Gap;

    /// <summary>Alle Muster fuer ein Rezept; leer, wenn die Anschluesse fuer dichte Reihen ungeeignet liegen.</summary>
    public static List<RowPattern> All(LayoutRequest step, List<LinePlan> plans) {
        // Auf den Kopf gestellt ist es dasselbe Muster, es faengt nur mit der anderen Reihe an.
        Dictionary<string, RowPattern> patterns = new Dictionary<string, RowPattern>();
        foreach(MachineView view in step.Views) {
            MachineView? turned = flipped(view, step.Views, mirror: true) ?? flipped(view, step.Views, mirror: false);
            if(turned == null) continue;
            foreach(Dictionary<int, int> sides in sidesFor(view)) {
                bool mixed = view.Ports.Any(p => p.Dir == Dir.East && p.Fluid != null && view.Ports.Any(q =>
                    q.Dir == Dir.West && q.Fluid != null && q.Fluid != p.Fluid && q.Y == p.Y));
                if(mixed && sides.ContainsValue(Chain)) continue;
                foreach(LinePlan plan in plans) {
                    RowPattern p = new RowPattern { Step = step, Plan = plan, Views = new[] { view, turned }, SideOf = sides, Gap = mixed ? 1 : 0 };
                    patterns.TryAdd(string.Join("/", new[] { p.shapeOf(0), p.shapeOf(1) }.OrderBy(s => s, StringComparer.Ordinal)), p);
                }
            }
        }
        return patterns.Values.ToList();
    }

    // Was an der Ober- und der Unterseite einer Reihe liegt, als vergleichbarer Text.
    private string shapeOf(int view) => string.Join("|", new[] { (Side: view, Facing: Dir.North), (Side: 1 - view, Facing: Dir.South) }.Select(x =>
        string.Join(",", Plan.Lines.Where(l => l.Side == x.Side).OrderBy(l => l.Far).Select(l => $"{l.Name}{l.Output}{l.Far}"))
        + ":" + string.Join(",", Views[view].Ports.Where(p => p.Dir == x.Facing && p.Fluid != null && SideOf[p.Group] == x.Side)
            .OrderBy(p => p.X).Select(p => $"{p.Fluid}{p.Output}{p.X}"))))
        + Gap + string.Join(",", SideOf.Where(g => g.Value == Chain).Select(g => g.Key).OrderBy(g => g));

    /// <summary>Dasselbe Muster mit einem Tile mehr zwischen den Maschinen: Platz fuer Masten und Rohre.</summary>
    public RowPattern Wider() => new RowPattern { Step = Step, Plan = Plan, Views = Views, SideOf = SideOf, Gap = Gap + 1 };

    /// <summary>Dieselbe Maschine auf dem Kopf: gespiegelt, damit die Anschluesse uebereinander liegen, sonst gedreht.</summary>
    private static MachineView? flipped(MachineView view, IReadOnlyList<MachineView> views, bool mirror) {
        List<MachinePort> ports = view.Ports.Select(p => mirror
            ? p with { Y = view.Height - 1 - p.Y, Dir = Dir.Horizontal(p.Dir) ? p.Dir : Dir.Opposite(p.Dir) }
            : p with { X = view.Width - 1 - p.X, Y = view.Height - 1 - p.Y, Dir = Dir.Opposite(p.Dir) }).ToList();
        HashSet<MachinePort> wanted = ports.Select(p => p with { Group = 0 }).ToHashSet();
        MachineView? real = views.FirstOrDefault(v => v.Width == view.Width && v.Height == view.Height
            && wanted.SetEquals(v.Ports.Select(p => p with { Group = 0 })));
        return real == null ? null : new MachineView(view.Width, view.Height, real.Direction, real.Mirror, ports);
    }

    // Jede Fluidbox braucht einen Anschluss auf einer Laengsseite oder einen durchgehenden von Ost nach West.
    private static List<Dictionary<int, int>> sidesFor(MachineView view) {
        List<Dictionary<int, int>> all = new List<Dictionary<int, int>> { new Dictionary<int, int>() };
        foreach(IGrouping<int, MachinePort> group in view.Ports.Where(p => p.Fluid != null).GroupBy(p => p.Group)) {
            List<int> options = new List<int>();
            // Zwei Ausgaenge nebeneinander verbindet das Spiel nicht, dafuer muessen es Durchgaenge sein.
            if(group.Any(p => p.Dir == Dir.East && p.Through && group.Any(q => q.Dir == Dir.West && q.Through && q.Y == p.Y))) options.Add(Chain);
            if(group.Any(p => p.Dir == Dir.North)) options.Add(0);
            if(group.Any(p => p.Dir == Dir.South)) options.Add(1);
            all = all.SelectMany(a => options.Select(o => new Dictionary<int, int>(a) { [group.Key] = o })).ToList();
        }
        // Zwei verschiedene Fluids koennen nicht auf derselben Hoehe durch die Reihe laufen; das hat `mixed` schon ausgeschlossen.
        return all.OrderBy(a => a.Values.Count(v => v != Chain)).ThenBy(a => Math.Abs(a.Values.Count(v => v == 0) - a.Values.Count(v => v == 1))).Take(6).ToList();
    }
}

/// <summary>Ein Gang zwischen zwei Reihen, fertig verlegt. x = 0 ist das erste Tile der ersten Maschine, y = 0 die oberste Zeile.</summary>
internal sealed class Aisle {
    public required int Width { get; init; }
    public List<LayoutEntity> Entities { get; } = new List<LayoutEntity>();
    public List<Tile> Poles { get; } = new List<Tile>();
    public List<Tile> Lamps { get; } = new List<Tile>();
    /// <summary>Belts, die an der Sammelstrasse enden.</summary>
    public List<AisleBelt> Belts { get; } = new List<AisleBelt>();
    /// <summary>Je Rohrnetz des Gangs die Stellen, an denen es zur Sammelstrasse offen ist.</summary>
    public List<(string Ware, List<Crossing> At)> Exits { get; } = new List<(string, List<Crossing>)>();
    /// <summary>Offene Rohrseiten, an die kein fremdes Rohr stossen darf.</summary>
    public List<(string Ware, Tile Outside, int Dir)> Open { get; } = new List<(string, Tile, int)>();
}

/// <param name="End">Letztes Tile des Belts im Gang.</param>
/// <param name="Upper">So viele Maschinen der Reihe oberhalb benutzen ihn.</param>
/// <param name="Back">Bei einer <see cref="BeltLine.Snake"/> das letzte Tile des Rueckwegs.</param>
internal sealed record AisleBelt(BeltLine Line, Tile End, int Dir, int Upper, int Lower, Tile? Back = null) {
    public int Served => Upper + Lower;
}

/// <summary>
/// Verlegt den Inhalt eines Gangs: Belts, Inserter, Rohre entlang der Reihen und Masten.
///
/// Jeder Gang ist eine kleine Aufgabe fuer sich, weil links und rechts davon Maschinen stehen. Alle Gaenge
/// derselben Form sind gleich und werden nur einmal gerechnet, deshalb bleibt auch ein Block mit einigen
/// Hundert Maschinen in Sekunden loesbar.
/// </summary>
internal sealed class AisleSolver {
    /// <summary>Spalten zwischen Maschine und Sammelstrasse.</summary>
    public const int Lead = 1;
    // Fuer so viele Maschinen je Reihe werden die Muster vermessen.
    private const int sample = 3;
    // Hinter Belts und Inserter-Tempo steckt immer etwas Leerlauf, beim Ablegen auf einen vollen Belt noch mehr.
    private const double inserterMargin = 0.8, outputMargin = 0.75;
    // Auf dem Ring kommt nicht staendig vorbei, was die Maschine gerade braucht. Holt ein Inserter mehrere Waren, steht er
    // ausserdem oft mit einer da, die gerade nicht hineinpasst.
    private const double loopMargin = 0.5, mixedMargin = 0.35;
    // So viele Filter hat ein Inserter.
    private const int filterSlots = 5;

    private readonly LayoutParts parts;
    private readonly ConcurrentDictionary<(RowPattern, int Side, int Along, int Upper, int Lower), Lazy<Aisle?>> solved =
        new ConcurrentDictionary<(RowPattern, int, int, int, int), Lazy<Aisle?>>();

    private readonly ConcurrentDictionary<(RowPattern, int), (int, int)> measured = new ConcurrentDictionary<(RowPattern, int), (int, int)>();

    public AisleSolver(LayoutParts parts) {
        this.parts = parts;
    }

    /// <summary>Lage der Belts quer zum Gang. Of: 0 nur fuer die obere Reihe, 1 nur fuer die untere, sonst fuer beide.</summary>
    /// <param name="Split">Zwischen den Belts der beiden Reihen ist Platz, dort treffen sich ihre Rohre.</param>
    private sealed record Shape(int Width, bool Split, IReadOnlyList<(BeltLine Line, int V, int Of)> Belts) {
        public Shape(int width, params (BeltLine Line, int V)[] shared) : this(width, false, shared.Select(b => (b.Line, b.V, common)).ToList()) { }

        private const int common = -1;
    }

    /// <param name="side">Seite des Musters, die in diesen Gang zeigt.</param>
    /// <param name="along">Richtung von der Sammelstrasse weg.</param>
    /// <param name="upper">Maschinen der Reihe oberhalb, 0 am Rand des Stapels.</param>
    /// <param name="lower">Maschinen der Reihe unterhalb.</param>
    /// <returns>Null, wenn Belts, Inserter und Rohre nicht zusammen hineinpassen.</returns>
    public Aisle? Solve(RowPattern pattern, int side, int along, int upper, int lower) =>
        solved.GetOrAdd((pattern, side, along, upper, lower), key => new Lazy<Aisle?>(() => {
            foreach(Shape shape in shapes(pattern, side, upper > 0, lower > 0)) {
                Aisle? aisle = build(pattern, side, along, upper, lower, shape);
                if(aisle != null) return aisle;
            }
            return null;
        })).Value;

    /// <summary>
    /// Das Muster mit verschieden viel Abstand zwischen den Maschinen: Mehr Abstand kostet Laenge, laesst dafuer
    /// manchmal schmalere Gaenge zu oder macht sie ueberhaupt erst moeglich. Leer, wenn nicht einmal eine Reihe geht.
    /// </summary>
    public List<RowPattern> Spaced(RowPattern pattern) {
        List<RowPattern> useful = new List<RowPattern>();
        (int Rows, int Width) best = (0, 0);
        for(int i = 0; i < 3; i++, pattern = pattern.Wider()) {
            (int Rows, int Width) here = measure(pattern, sample);
            if(here.Rows < best.Rows || here.Rows == best.Rows && here.Width >= best.Width) continue;
            best = here;
            useful.Add(pattern);
        }
        return useful;
    }

    /// <summary>Wie viele Reihen uebereinander gehen (3 = beliebig viele) und wie breit beide Gaenge zusammen sind.</summary>
    /// <param name="longest">Laenger wird keine Reihe; ganz kurze lassen sich leichter stapeln.</param>
    public (int Rows, int Width) Measure(RowPattern pattern, int longest = sample) =>
        measured.GetOrAdd((pattern, Math.Clamp(longest, 1, sample)), key => measure(key.Item1, key.Item2));

    private (int Rows, int Width) measure(RowPattern pattern, int sample) {
        (int Rows, int Width) best = (0, 0);
        foreach(int along in new[] { Dir.West, Dir.East }) {
            Aisle? a = Solve(pattern, 0, along, sample, sample), b = Solve(pattern, 1, along, sample, sample);
            bool first = Solve(pattern, 0, along, 0, sample) != null && Solve(pattern, 1, along, sample, 0) != null;
            bool second = Solve(pattern, 1, along, 0, sample) != null && Solve(pattern, 0, along, sample, 0) != null;
            int rows = !first && !second ? 0 : a != null && b != null ? 3 : a != null || b != null ? 2 : 1;
            if(rows > best.Rows) best = (rows, (a?.Width ?? b?.Width ?? 0) + (b?.Width ?? a?.Width ?? 0));
        }
        return best;
    }

    private static IEnumerable<Shape> shapes(RowPattern pattern, int side, bool upper, bool lower) {
        List<BeltLine> lines = pattern.Plan.Lines.Where(l => l.Side == side).OrderBy(l => l.Far).ToList();
        bool both = upper && lower, pipes = pattern.FluidsAt(side) > 0;
        // Ab drei Fluids brauchen die Tunnel zu den hinteren Rohren selbst noch Platz.
        int lanesMost = pattern.FluidsAt(side) > 2 ? 7 : 4;
        if(lines.Count == 0) {
            int least = Math.Max(pipes ? 1 : 0, pattern.PowerSide == side ? 1 : 0);
            for(int width = least; width <= least + 4; width++) yield return new Shape(width);
        } else if(lines[0].Snake) {
            // Hin auf einem Belt und zurueck auf dem anderen; an jedem steht eine Reihe.
            BeltLine l = lines[0];
            for(int lanes = 0; lanes < (pipes ? lanesMost : 1); lanes++) {
                if(both) yield return new Shape(4 + lanes, lanes > 0, new[] { (l, 1, 0), (l, 2 + lanes, 1) });
                else if(upper) yield return new Shape(3 + lanes, false, new[] { (l, 1, 0), (l, 2, 1) });
                else yield return new Shape(3 + lanes, false, new[] { (l, lanes, 0), (l, lanes + 1, 1) });
            }
            yield break;
        } else if(lines.Count == 1) {
            // Mit langen Inserter bleibt zwischen Maschine und Belt eine Fahrspur fuer ein zweites Rohr.
            if(both) {
                yield return new Shape(3, (lines[0], 1));
                yield return new Shape(4, (lines[0], 1));
                yield return new Shape(4, (lines[0], 2));
                yield return new Shape(5, (lines[0], 2));
            } else {
                yield return new Shape(2, (lines[0], upper ? 1 : 0));
                yield return new Shape(3, (lines[0], upper ? 2 : 0));
                if(pipes) for(int lanes = 1; lanes < lanesMost; lanes++) yield return new Shape(2 + lanes, (lines[0], upper ? 1 : lanes));
            }
        } else if(both) {
            yield return new Shape(4, (lines[0], 1), (lines[1], 2));
            yield return new Shape(4, (lines[1], 1), (lines[0], 2));
        } else {
            for(int lanes = 0; lanes < (pipes ? lanesMost : 1); lanes++) {
                yield return new Shape(3 + lanes, (lines[0], upper ? 1 : lanes + 1), (lines[1], upper ? 2 : lanes));
                yield return new Shape(3 + lanes, (lines[1], upper ? 1 : lanes + 1), (lines[0], upper ? 2 : lanes));
            }
        }
        if(!both || !pipes || lines.Count == 0) yield break;
        // Jede Reihe mit eigenen Belts, dazwischen die Rohre. Sie kommen unter den Belts durch dorthin.
        for(int lanes = 1; lanes < lanesMost; lanes++) {
            int width = 2 * (lines.Count + 1) + lanes;
            yield return new Shape(width, true, lines.SelectMany((l, i) => new[] { (l, i + 1, 0), (l, width - 2 - i, 1) }).ToList());
        }
    }

    private Aisle? build(RowPattern pattern, int side, int along, int upper, int lower, Shape shape) {
        int length = pattern.Span(Math.Max(upper, lower)), w = shape.Width;
        Aisle aisle = new Aisle { Width = w };
        if(w == 0) return aisle;
        // Ein Rand von einem Tile steht fuer die Maschinen ober- und unterhalb.
        Tile origin = new Tile(along == Dir.West ? length : Lead + 1, 1);
        Router router = new Router(parts.BeltReach, parts.PipeReach, length + Lead + 2, w + 2);
        Tile at(int u, int v) => new Tile(origin.X + u * Dir.Dx[along], origin.Y + v);
        Tile world(Tile t) => new Tile(t.X - origin.X, t.Y - origin.Y);
        for(int x = 0; x < router.Width; x++) {
            for(int y = 0; y < router.Height; y++) {
                if(x == 0 || y == 0 || x == router.Width - 1 || y == router.Height - 1) router.Block(new Tile(x, y));
            }
        }

        List<Net> nets = new List<Net>();
        Net netOf(string name) {
            Net? net = nets.FirstOrDefault(n => n.Name == name);
            if(net != null) return net;
            net = new Net { Id = nets.Count + 1, Name = name, Kind = NetKind.Pipe };
            net.Ports.Add(new List<Crossing>());
            nets.Add(net);
            return net;
        }
        List<(Tile From, Tile To)> consumers = new List<(Tile, Tile)>();
        HashSet<Tile> keepFree = new HashSet<Tile>(), good = new HashSet<Tile>();
        int[] reach = new int[shape.Belts.Count];
        for(int role = 0; role < 2; role++) {
            int count = role == 0 ? upper : lower;
            if(count == 0) continue;
            // Die obere Reihe zeigt mit ihrer Unterseite in den Gang, die untere mit ihrer Oberseite.
            MachineView view = pattern.Views[role == 0 ? 1 - side : side];
            int facing = role == 0 ? Dir.South : Dir.North, v = role == 0 ? 0 : w - 1;
            int offset(MachinePort p) => along == Dir.West ? view.Width - 1 - p.X : p.X;
            List<MachinePort> ports = view.Ports.Where(p => p.Dir == facing).ToList();
            List<int> used = ports.Where(p => p.Fluid != null && pattern.SideOf[p.Group] == side).Select(offset).ToList();
            List<int> mine = Enumerable.Range(0, shape.Belts.Count).Where(i => shape.Belts[i].Of != 1 - role).ToList();
            List<(int Offset, BeltLine Line, string Inserter, List<LayoutWare>? Only)>? inserters = place(pattern, view.Width, used,
                mine.Select(i => (shape.Belts[i].Line, role == 0 ? shape.Belts[i].V : w - 1 - shape.Belts[i].V)).ToList());
            if(inserters == null) return null;

            for(int m = 0; m < count; m++) {
                int u0 = m * (pattern.Length + pattern.Gap);
                foreach(IGrouping<int, MachinePort> group in ports.GroupBy(p => p.Fluid != null && pattern.SideOf[p.Group] == side ? p.Group : -1)) {
                    List<Tile> outside = group.Select(p => at(u0 + offset(p), v)).ToList();
                    if(group.Key < 0) {
                        foreach(Tile t in outside) router.ForbidEdge(t, facing);
                        continue;
                    }
                    MachinePort any = group.First();
                    // Liegt ein Belt dazwischen, haben die Rohre der beiden Reihen nichts miteinander zu tun.
                    string ware = (any.Output ? "deliver:" : "request:") + any.Fluid;
                    Net net = netOf(shape.Belts.Count > 0 && !shape.Split ? $"{ware}@{role}" : ware);
                    net.Ports.Add(outside.Select(t => new Crossing(t, facing)).ToList());
                    foreach(Tile t in outside) router.OwnEdge(t, facing, net.Id);
                    for(int i = 0; i < 2; i++) keepFree.Add(outside[0].Step(facing, i));
                }
                foreach((int o, BeltLine line, string name, List<LayoutWare>? only) in inserters) {
                    Tile t = at(u0 + o, v);
                    router.Block(t);
                    int grab = line.Output ? Dir.Opposite(facing) : facing;
                    JsonObject? filter = only == null ? null : new JsonObject {
                        ["use_filters"] = true,
                        ["filters"] = new JsonArray(only.Select((ware, i) =>
                            (JsonNode)new JsonObject { ["index"] = i + 1, ["name"] = ware.Name, ["quality"] = "normal", ["comparator"] = "=" }).ToArray())
                    };
                    aisle.Entities.Add(LayoutTools.Single(name, world(t), grab, filter));
                    consumers.Add((t, t));
                    int belt = mine.First(i => shape.Belts[i].Line == line);
                    reach[belt] = Math.Max(reach[belt], u0 + o);
                }
                if(pattern.PowerSide == side) {
                    Tile a = at(u0, v), b = at(u0 + pattern.Length - 1, v);
                    int near = role == 0 ? 0 : w + 1, far = role == 0 ? 1 - pattern.Depth : w + pattern.Depth;
                    consumers.Add((new Tile(Math.Min(a.X, b.X), Math.Min(near, far)), new Tile(Math.Max(a.X, b.X), Math.Max(near, far))));
                }
            }
            for(int u = 0; u < length; u++) good.Add(at(u, v));
        }

        void lay(int u, int v, int dir) {
            router.Block(at(u, v));
            aisle.Entities.Add(LayoutTools.Single(parts.Belt, world(at(u, v)), dir));
        }
        if(shape.Belts.Count == 2 && shape.Belts[0].Line.Snake) {
            // Links der Sammelstrasse geht die Schlange von unten nach oben durch die Gaenge, rechts wieder hinunter; ein Ring umgekehrt.
            (int enter, int leave) = along == Dir.West != shape.Belts[0].Line.Loop ? (shape.Belts[1].V, shape.Belts[0].V) : (shape.Belts[0].V, shape.Belts[1].V);
            int last = reach.Max(), turn = leave > enter ? Dir.South : Dir.North;
            for(int u = -Lead; u < last; u++) lay(u, enter, along);
            for(int v = enter; v != leave; v += Math.Sign(leave - enter)) lay(last, v, turn);
            for(int u = last; u >= -Lead; u--) lay(u, leave, Dir.Opposite(along));
            aisle.Belts.Add(new AisleBelt(shape.Belts[0].Line, world(at(-Lead, enter)), along, upper, lower, world(at(-Lead, leave))));
        } else for(int i = 0; i < shape.Belts.Count; i++) {
            (BeltLine line, int v, int of) = shape.Belts[i];
            int dir = line.Output ? Dir.Opposite(along) : along;
            for(int u = -Lead; u <= reach[i]; u++) lay(u, v, dir);
            aisle.Belts.Add(new AisleBelt(line, world(at(-Lead, v)), dir, of == 1 ? 0 : upper, of == 0 ? 0 : lower));
        }
        foreach(Net net in nets) {
            for(int v = 0; v < w; v++) {
                if(shape.Belts.All(b => b.V != v)) net.Ports[0].Add(new Crossing(at(-Lead, v), along));
            }
        }

        List<Tile>? poles = LayoutTools.PlacePoles(parts, router, consumers, keepFree, good);
        if(poles == null) return null;
        foreach(Tile t in poles) router.Block(t);
        if(!router.Route(nets, 40, () => false)) return null;
        // Der letzte Punkt liegt neben der Sammelstrasse: Von dort kommt der Strom, so weit muss die Kette reichen.
        if(poles.Count > 0 && !LayoutTools.Join(parts, poles.Take(1).ToList(), poles.Skip(1).Append(at(-Lead, upper > 0 ? -1 : w))
            .Select(p => new List<Tile> { p }).ToList(), router, router.IsFree, poles)) return null;

        aisle.Poles.AddRange(poles.Select(world));
        aisle.Lamps.AddRange(LayoutTools.Lamps(parts, poles, router.IsFree).Select(world));
        foreach(Net net in nets) {
            string ware = net.Name.Split('@')[0];
            List<Crossing> exits = new List<Crossing>();
            foreach(Piece p in net.Pieces) {
                aisle.Entities.Add(LayoutTools.Entity(parts, new Piece { Kind = p.Kind, At = world(p.At), Dir = p.Dir }));
                for(int d = 0; d < 4; d++) {
                    if(p.Kind == PieceKind.PipeDown && d != p.Dir) continue;
                    Tile outside = p.At.Step(d);
                    aisle.Open.Add((ware, world(outside), d));
                    if(d == Dir.Opposite(along) && p.At.X == at(-Lead, 0).X) exits.Add(new Crossing(world(outside), d));
                }
            }
            aisle.Exits.Add((ware, exits));
        }
        return aisle;
    }

    /// <summary>Verteilt die Inserter einer Maschinenseite; null, wenn sie nicht hinpassen.</summary>
    /// <param name="lines">Belt und sein Abstand von der Maschine: 2 braucht lange Inserter.</param>
    private List<(int, BeltLine, string, List<LayoutWare>?)>? place(RowPattern pattern, int length, List<int> ports, List<(BeltLine Line, int Distance)> lines) {
        List<(BeltLine Line, string Name, List<LayoutWare>? Only)> wanted = new List<(BeltLine, string, List<LayoutWare>?)>();
        bool sorted = pattern.Plan.Lines.Count(l => l.Output) > 1;
        foreach((BeltLine line, int distance) in lines) {
            if(distance > 2) return null;
            InserterKind kind = distance == 2 ? parts.LongInserter : parts.Inserter;
            if(line.Loop) {
                List<List<LayoutWare>> hands = share(line, kind);
                if(hands.Count > 1 && distance == 1 && parts.FastInserter != null) hands = share(line, kind = parts.FastInserter);
                wanted.AddRange(hands.Select(h => (line, kind.Name, hands.Count > 1 ? h : null)));
                continue;
            }
            int count = need(line, kind);
            if(distance == 1 && count > 1 && parts.FastInserter != null) {
                kind = parts.FastInserter;
                count = need(line, kind);
            }
            for(int i = 0; i < count; i++) wanted.Add((line, kind.Name, line.Output && sorted ? line.Wares : null));
        }
        List<int> free = Enumerable.Range(0, length).Except(ports).ToList();
        if(wanted.Count > free.Count) return null;
        List<int> chosen = free
            .OrderByDescending(o => ports.Count == 0 ? 3 : Math.Min(3, ports.Min(p => Math.Abs(p - o))))
            .ThenBy(o => Math.Abs(o - (length - 1) / 2.0)).Take(wanted.Count).OrderBy(o => o).ToList();
        return wanted.Select((x, i) => (chosen[i], x.Line, x.Name, x.Only)).ToList();
    }

    /// <summary>Was jeder Inserter am Ring holt: Mengenstarkes bekommt eigene, vom Rest teilen sich mehrere Waren einen.</summary>
    private static List<List<LayoutWare>> share(BeltLine line, InserterKind kind) {
        double most = kind.PerSecond * mixedMargin;
        if(line.PerMachine <= most) return new List<List<LayoutWare>> { line.Wares };
        List<List<LayoutWare>> hands = new List<List<LayoutWare>>();
        foreach(LayoutWare w in line.Wares.OrderByDescending(w => w.PerMachine)) {
            List<LayoutWare>? hand = hands.FirstOrDefault(h => h.Count < filterSlots && h.Sum(x => x.PerMachine) + w.PerMachine <= most);
            if(hand != null) hand.Add(w);
            else for(int i = 0; i < Math.Max(1, (int)Math.Ceiling(w.PerMachine / (kind.PerSecond * loopMargin) - 1e-6)); i++) hands.Add(new List<LayoutWare> { w });
        }
        return hands;
    }

    private static int need(BeltLine line, InserterKind kind) =>
        Math.Max(1, (int)Math.Ceiling(line.PerMachine / (kind.PerSecond * (line.Output ? outputMargin : inserterMargin)) - 1e-6));
}

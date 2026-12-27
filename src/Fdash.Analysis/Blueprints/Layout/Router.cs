namespace Fdash.Analysis.Blueprints.Layout;

/// <summary>Himmelsrichtungen als 0 = Nord, 1 = Ost, 2 = Sued, 3 = West; im Blueprint mal 4.</summary>
internal static class Dir {
    public const int North = 0, East = 1, South = 2, West = 3;
    public static readonly int[] Dx = { 0, 1, 0, -1 };
    public static readonly int[] Dy = { -1, 0, 1, 0 };
    public static int Opposite(int d) => (d + 2) & 3;
    public static int Left(int d) => (d + 3) & 3;
    public static int Right(int d) => (d + 1) & 3;
    public static bool Horizontal(int d) => (d & 1) == 1;
}

internal readonly record struct Tile(int X, int Y) {
    public Tile Step(int dir, int count = 1) => new Tile(X + Dir.Dx[dir] * count, Y + Dir.Dy[dir] * count);
}

internal enum PieceKind { Belt, BeltDown, BeltUp, Splitter, Pipe, PipeDown }

/// <summary>
/// Ein verlegtes Teil. Bei <see cref="PieceKind.PipeDown"/> zeigt <c>Dir</c> auf die offene Seite wie im
/// Blueprint, der Tunnel geht nach hinten weg. Ein Splitter belegt <c>At</c> und <c>Side</c>.
/// </summary>
internal sealed class Piece {
    public PieceKind Kind;
    public Tile At;
    public int Dir;
    public Tile Side;
    /// <summary>Aus welchen Bewegungsrichtungen schon etwas hineinlaeuft, als Bitmaske.</summary>
    public int Entering;
}

/// <summary>Start eines Weges: das Tile und die Bewegungsrichtung, mit der man es betritt.</summary>
internal readonly record struct Crossing(Tile At, int Dir);

/// <summary>Ein schon liegender Belt als Ziel, mit den Bewegungsrichtungen (Bitmaske), aus denen man hineinlaufen darf.</summary>
internal readonly record struct BeltGoal(Tile At, int Allowed) {
    /// <summary>Anfang eines Belts mit dieser Laufrichtung: von hinten oder von der Seite, nur nicht von vorn.</summary>
    public static BeltGoal Into(Tile at, int beltDir) => new BeltGoal(at, 15 & ~(1 << Dir.Opposite(beltDir)));
    public bool Allows(int dir) => (Allowed & (1 << dir)) != 0;
}

internal enum NetKind {
    /// <summary>Belt von einer Quelle zu mehreren Zielen, geteilt mit Splittern.</summary>
    BeltFan,
    /// <summary>Belt von mehreren Quellen zu einem Ziel, seitlich zusammengefuehrt.</summary>
    BeltMerge,
    Pipe
}

internal sealed class Net {
    public required int Id { get; init; }
    public required string Name { get; init; }
    public required NetKind Kind { get; init; }
    /// <summary>Nur Belts: Betreten des ersten freien Tiles.</summary>
    public List<Crossing> Sources { get; } = new List<Crossing>();
    /// <summary>
    /// Nur <see cref="NetKind.BeltMerge"/>: Was jede Quelle auf der linken und rechten Spur mitbringt. Ist es
    /// angegeben, faehrt kein Belt dort auf, wo er eine Spur ueber <see cref="LaneLimit"/> belasten wuerde.
    /// </summary>
    public List<(double Left, double Right)> Loads { get; } = new List<(double, double)>();
    public double LaneLimit { get; init; } = double.MaxValue;
    /// <summary>Nur Belts.</summary>
    public List<BeltGoal> Goals { get; } = new List<BeltGoal>();
    /// <summary>
    /// Nur Rohre: je Verbraucher die Anschluesse, von denen einer genuegt; das Tile davor und die Richtung vom
    /// Anschluss weg. Der erste Eintrag ist der Ausgangspunkt.
    /// </summary>
    public List<List<Crossing>> Ports { get; } = new List<List<Crossing>>();
    public bool Empty => Sources.Count == 0 && Ports.Count < 2;

    public List<Piece> Pieces { get; } = new List<Piece>();
    public HashSet<int> Used { get; } = new HashSet<int>();
    public bool Routed { get; set; }
}

/// <summary>
/// Verlegt alle Belts und Rohre eines Blocks gleichzeitig.
///
/// Verfahren wie bei Leiterplatten ("negotiated congestion"): Jedes Netz sucht sich den billigsten Weg
/// und darf dabei andere kreuzen. Umkaempfte Stellen werden von Runde zu Runde teurer, bis sich die Netze
/// ausweichen. Das findet Loesungen, die eine feste Reihenfolge verbaut haette.
///
/// Was sich in die Quere kommen kann, steht als Ressource in einem Feld: die Oberflaeche je Tile, die
/// Tunnel je Tile und Achse (getrennt fuer Belts und Rohre, weil sich gleiche Tunnel auf einer Linie
/// falsch paaren) und bei Rohren die Kante zwischen zwei Tiles, denn nebeneinander liegende Rohre
/// verbinden sich von selbst.
/// </summary>
internal sealed class Router {
    private const int surface = 0, beltTunnelH = 1, beltTunnelV = 2, pipeTunnelH = 3, pipeTunnelV = 4, edgeH = 5, edgeV = 6;
    private const int foreign = -1;

    private readonly int area;
    private readonly bool[] solid;
    private readonly float[] extra;
    private readonly int[] edgeOwner;
    private readonly int[] use;
    private readonly float[] history;
    private readonly int beltReach;
    private readonly int pipeReach;
    private float pressure = 1;
    private bool crossedItself;

    public int Width { get; }
    public int Height { get; }

    /// <summary>Woran <see cref="Route"/> gescheitert ist: Name des Netzes, das kein Durchkommen hatte, sonst "crowded".</summary>
    public string? Stuck { get; private set; }

    // Suchzustand: Tile mal Bewegungsrichtung. Der Stempel spart das Leeren der Felder.
    private readonly float[] best;
    private readonly int[] seen;
    private readonly int[] from;
    private readonly short[] move;
    private readonly bool[] done;
    private int stamp;
    // Rechteck um alle Ziele; der Abstand dorthin ist die Schaetzung fuer den Restweg.
    private int goalLeft, goalTop, goalRight, goalBottom;
    private float perTile;
    private readonly PriorityQueue<int, float> open = new PriorityQueue<int, float>();

    /// <param name="beltReach">Groesster Abstand zwischen Ein- und Ausgang eines Belt-Tunnels.</param>
    /// <param name="pipeReach">Dasselbe fuer Rohre.</param>
    public Router(int beltReach, int pipeReach, int width, int height) {
        this.beltReach = beltReach;
        this.pipeReach = pipeReach;
        Width = width;
        Height = height;
        area = width * height;
        solid = new bool[area];
        extra = new float[area];
        edgeOwner = new int[2 * area];
        use = new int[7 * area];
        history = new float[7 * area];
        best = new float[4 * area];
        seen = new int[4 * area];
        from = new int[4 * area];
        move = new short[4 * area];
        done = new bool[4 * area];
    }

    public bool Inside(Tile t) => t.X >= 0 && t.Y >= 0 && t.X < Width && t.Y < Height;
    private int index(Tile t) => t.Y * Width + t.X;

    public void Block(Tile t) {
        if(Inside(t)) solid[index(t)] = true;
    }

    public void Unblock(Tile t) {
        if(Inside(t)) solid[index(t)] = false;
    }

    public bool IsBlocked(Tile t) => !Inside(t) || solid[index(t)];

    /// <summary>Ob nach dem Verlegen noch nichts auf dem Tile steht.</summary>
    public bool IsFree(Tile t) => Inside(t) && !solid[index(t)] && use[index(t)] == 0;

    /// <summary>Macht ein Tile unattraktiv, ohne es zu sperren.</summary>
    public void Discourage(Tile t, float cost) {
        if(Inside(t)) extra[index(t)] += cost;
    }

    /// <summary>Kante, an der ein Gebaeude einen Rohranschluss hat. Nur das genannte Netz darf dort ein Rohr oeffnen.</summary>
    /// <param name="outside">Tile vor dem Anschluss.</param>
    /// <param name="outward">Richtung vom Gebaeude weg.</param>
    public void OwnEdge(Tile outside, int outward, int net) {
        int e = edge(outside, Dir.Opposite(outward));
        if(e < 0) return;
        ref int owner = ref edgeOwner[e - edgeH * area];
        owner = owner == 0 || owner == net ? net : foreign;
    }

    /// <summary>Anschluss, an den kein Rohr darf (unbenutzte Fluidbox).</summary>
    public void ForbidEdge(Tile outside, int outward) => OwnEdge(outside, outward, foreign);

    // Kante zwischen t und t+d; jede Kante hat genau eine Nummer.
    private int edge(Tile t, int d) {
        Tile a = d == Dir.West || d == Dir.North ? t.Step(d) : t;
        if(!Inside(a)) return -1;
        return (Dir.Horizontal(d) ? edgeH : edgeV) * area + index(a);
    }

    /// <summary>Verlegt alle Netze. False, wenn sich nach allen Runden noch welche in die Quere kommen.</summary>
    public bool Route(List<Net> nets, int rounds, Func<bool> cancelled) {
        pressure = 0.6f;
        List<Net> todo = nets;
        for(int round = 0; round < rounds; round++) {
            foreach(Net net in todo) {
                if(cancelled()) return false;
                bool found = false;
                for(int attempt = 0; attempt < 6 && !found; attempt++) {
                    rip(net);
                    crossedItself = false;
                    found = routeNet(net);
                    if(!found && !crossedItself) break;
                }
                if(!found) {
                    Stuck = net.Name;
                    return false;
                }
                claim(net);
            }
            HashSet<int> crowded = new HashSet<int>();
            foreach(Net net in nets) {
                foreach(int r in net.Used) if(use[r] > 1) crowded.Add(r);
            }
            if(crowded.Count == 0) return true;
            foreach(int r in crowded) history[r] += 1.2f;
            pressure *= 1.5f;
            todo = nets.Where(n => n.Used.Overlaps(crowded)).ToList();
        }
        Stuck = "crowded";
        return false;
    }

    private void rip(Net net) {
        // Ein abgebrochener Versuch steht zwar in Used, ist aber nie eingetragen worden.
        if(net.Routed) foreach(int r in net.Used) use[r]--;
        net.Used.Clear();
        net.Pieces.Clear();
        net.Routed = false;
    }

    private void claim(Net net) {
        foreach(int r in net.Used) use[r]++;
        net.Routed = true;
    }

    private bool routeNet(Net net) => net.Kind switch {
        NetKind.BeltFan => routeFan(net),
        NetKind.BeltMerge => routeMerge(net),
        _ => routePipes(net)
    };

    // Kosten einer Ressource fuer das gerade verlegte Netz; dessen eigene Belegung ist schon ausgetragen.
    private float price(int r) => history[r] + (use[r] > 0 ? pressure * (1 + use[r]) : 0);

    // --------------------------------------------------------------- Belts

    private bool routeFan(Net net) {
        List<BeltGoal> missing = net.Goals.ToList();
        Dictionary<Tile, Piece> tree = new Dictionary<Tile, Piece>();
        bool first = true;
        while(missing.Count > 0) {
            begin(missing.Select(g => g.At), 1);
            Dictionary<int, (Piece Tap, Tile Side)> taps = new Dictionary<int, (Piece, Tile)>();
            if(first) {
                foreach(Crossing s in net.Sources) push(state(s), 0, -1, 0);
            } else {
                foreach(Piece p in tree.Values) {
                    // Ein Splitter nimmt nur von hinten an, also nur auf gerader Strecke.
                    if(p.Kind != PieceKind.Belt || p.Entering != 1 << p.Dir) continue;
                    foreach(int side in new[] { Dir.Left(p.Dir), Dir.Right(p.Dir) }) {
                        Tile n = p.At.Step(side), next = n.Step(p.Dir);
                        if(IsBlocked(n) || !Inside(next) || tree.ContainsKey(n)) continue;
                        int s = state(new Crossing(next, p.Dir));
                        float cost = 2 + extra[index(n)] + price(index(n));
                        if(push(s, cost, -1, 0)) taps[s] = (p, n);
                    }
                }
            }
            Dictionary<int, BeltGoal> goals = new Dictionary<int, BeltGoal>();
            foreach(BeltGoal g in missing) {
                for(int d = 0; d < 4; d++) if(g.Allows(d)) goals[state(new Crossing(g.At, d))] = g;
            }
            int end = searchBelt(net, goals.ContainsKey, tree);
            if(end < 0) return false;
            missing.Remove(goals[end]);
            int start = trace(net, end, tree, belts: true);
            if(start == -2) return false;
            if(!first) {
                (Piece tap, Tile side) = taps[start];
                // Der neue Weg darf nicht ueber die zweite Haelfte seines eigenen Splitters laufen.
                if(tree.ContainsKey(side)) return selfCrossing(side) >= 0;
                tap.Kind = PieceKind.Splitter;
                tap.Side = side;
                net.Used.Add(index(side));
                tree[side] = tap;
            }
            first = false;
        }
        net.Pieces.AddRange(tree.Values.Distinct());
        return true;
    }

    private bool routeMerge(Net net) {
        Dictionary<Tile, Piece> tree = new Dictionary<Tile, Piece>();
        // Die vom Ziel fernste Quelle zuerst, die anderen treffen unterwegs auf ihren Belt.
        BeltGoal goal = net.Goals[0];
        List<(Crossing Start, double[] Lanes)> merged = new List<(Crossing, double[])>();
        foreach((Crossing source, int number) in net.Sources.Select((s, i) => (s, i))
            .OrderByDescending(s => Math.Abs(s.s.At.X - goal.At.X) + Math.Abs(s.s.At.Y - goal.At.Y))) {
            double[] lanes = net.Loads.Count == 0 ? Array.Empty<double>() : new[] { net.Loads[number].Left, net.Loads[number].Right };
            Dictionary<Tile, double[]> loads = new Dictionary<Tile, double[]>(), room = new Dictionary<Tile, double[]>();
            if(lanes.Length > 0) drive(merged, tree, net.LaneLimit, loads);
            begin(tree.Count > 0 ? tree.Keys : new[] { goal.At }, 1);
            push(state(source), 0, -1, 0);
            HashSet<int> goals = new HashSet<int>();
            for(int d = 0; d < 4; d++) if(goal.Allows(d)) goals.Add(state(new Crossing(goal.At, d)));
            // Ein zweiter Weg darf das Ziel nur ueber den Baum erreichen, sonst laufen zwei Belts ins selbe Tile.
            if(tree.Count > 0) goals.Clear();
            foreach(Piece p in tree.Values) {
                if(p.Kind != PieceKind.Belt) continue;
                for(int d = 0; d < 4; d++) {
                    if(d == Dir.Opposite(p.Dir) || (p.Entering & (1 << d)) != 0) continue;
                    if(lanes.Length > 0 && !bears(p, d, lanes)) continue;
                    goals.Add(state(new Crossing(p.At, d)));
                }
            }
            int end = searchBelt(net, goals.Contains, tree);
            if(end < 0) return false;
            if(tree.TryGetValue(tileOf(end), out Piece? joined)) joined.Entering |= 1 << (end & 3);
            if(trace(net, end, tree, belts: true) == -2) return false;
            merged.Add((source, lanes));

            bool bears(Piece p, int d, double[] extra) {
                // Auf gerader Strecke landet alles auf der naeheren Spur; dort muss bis zur Station Platz sein.
                if(p.Entering == 1 << p.Dir) return roomAt(p.At)[d == Dir.Right(p.Dir) ? 0 : 1] >= extra.Sum() - 1e-6;
                // In einer Kurve aendert sich auch, wie der bisherige Belt auffaehrt.
                p.Entering |= 1 << d;
                bool fine = drive(merged.Append((new Crossing(p.At, d), extra)), tree, net.LaneLimit, new Dictionary<Tile, double[]>());
                p.Entering &= ~(1 << d);
                return fine;
            }
            double[] roomAt(Tile t) {
                if(room.TryGetValue(t, out double[]? known)) return known;
                Piece p = tree[t];
                double[] own = loads.TryGetValue(t, out double[]? l) ? new[] { net.LaneLimit - l[0], net.LaneLimit - l[1] } : new[] { net.LaneLimit, net.LaneLimit };
                if(following(p, tree) is Piece next) {
                    double[] after = roomAt(next.At);
                    int side = sideLoad(next, p.Dir);
                    for(int s = 0; s < 2; s++) own[s] = Math.Min(own[s], after[side < 0 ? s : side]);
                }
                return room[t] = own;
            }
        }
        net.Pieces.AddRange(tree.Values.Distinct());
        return true;
    }

    /// <summary>Laesst die Quellen durch den Baum laufen und zaehlt die Last je Spur; false, wenn eine zu voll wird.</summary>
    private static bool drive(IEnumerable<(Crossing Start, double[] Lanes)> sources, Dictionary<Tile, Piece> tree, double limit, Dictionary<Tile, double[]> loads) {
        foreach((Crossing start, double[] lanes) in sources) {
            double[] now = { lanes[0], lanes[1] };
            int dir = start.Dir;
            for(Piece? p = tree.GetValueOrDefault(start.At); p != null; dir = p.Dir, p = following(p, tree)) {
                int side = sideLoad(p, dir);
                if(side >= 0) (now[side], now[1 - side]) = (now[0] + now[1], 0);
                if(!loads.TryGetValue(p.At, out double[]? sum)) loads[p.At] = sum = new double[2];
                for(int s = 0; s < 2; s++) if((sum[s] += now[s]) > limit + 1e-6) return false;
            }
        }
        return true;
    }

    /// <summary>Spur, auf der ein Belt beim seitlichen Auffahren landet: 0 links, 1 rechts, -1 geradeaus oder Kurve.</summary>
    private static int sideLoad(Piece p, int dir) =>
        p.Kind != PieceKind.Belt || dir == p.Dir || p.Entering == 1 << dir ? -1 : dir == Dir.Right(p.Dir) ? 0 : 1;

    private static Piece? following(Piece p, Dictionary<Tile, Piece> tree) {
        Tile t = p.At.Step(p.Dir);
        if(p.Kind != PieceKind.BeltDown) return tree.GetValueOrDefault(t);
        for(int i = 0; i < 16; i++, t = t.Step(p.Dir)) {
            if(tree.TryGetValue(t, out Piece? up) && up.Kind == PieceKind.BeltUp && up.Dir == p.Dir) return up;
        }
        return null;
    }

    private int searchBelt(Net net, Func<int, bool> isGoal, Dictionary<Tile, Piece> tree) {
        while(open.TryDequeue(out int s, out _)) {
            if(done[s]) continue;
            done[s] = true;
            if(isGoal(s)) return s;
            Tile t = tileOf(s);
            int d = s & 3, i = index(t);
            if(solid[i] || tree.ContainsKey(t)) continue;
            float here = best[s] + extra[i] + price(i);

            for(int o = 0; o < 4; o++) {
                if(o == Dir.Opposite(d)) continue;
                Tile next = t.Step(o);
                if(Inside(next)) push(state(new Crossing(next, o)), here + (o == d ? 1f : 1.2f), s, (short)o);
            }
            float tunnel = here;
            int kind = (Dir.Horizontal(d) ? beltTunnelH : beltTunnelV) * area;
            tunnel += price(kind + i);
            if(net.Used.Contains(kind + i)) continue;
            for(int k = 1; k <= beltReach; k++) {
                Tile exit = t.Step(d, k), next = exit.Step(d);
                if(!Inside(exit) || !Inside(next)) break;
                int e = index(exit);
                // Zwei Tunnel desselben Netzes auf einer Linie wuerden sich falsch paaren.
                if(net.Used.Contains(kind + e)) break;
                tunnel += price(kind + e);
                if(k == 1 || solid[e] || tree.ContainsKey(exit)) continue;
                push(state(new Crossing(next, d)), tunnel + k + 2.5f + extra[e] + price(e), s, (short)(16 + k));
            }
        }
        return -1;
    }

    // --------------------------------------------------------------- Rohre

    private bool routePipes(Net net) {
        Dictionary<Tile, Piece> tree = new Dictionary<Tile, Piece>();
        // Ziel ist das Betreten eines Anschlusses: das Tile dahinter, gegen dessen Richtung.
        Dictionary<int, List<Crossing>> left = new Dictionary<int, List<Crossing>>();
        foreach(List<Crossing> group in net.Ports.Skip(1)) {
            foreach(Crossing c in group) left[state(new Crossing(c.At.Step(Dir.Opposite(c.Dir)), Dir.Opposite(c.Dir)))] = group;
        }
        int open = net.Ports.Count - 1;
        bool first = true;
        while(open > 0) {
            // Ein langer Tunnel kostet nur gut ein Drittel je Tile.
            begin(left.Values.SelectMany(g => g).Select(c => c.At), 0.35f);
            if(first) {
                foreach(Crossing c in net.Ports[0]) push(state(c), 0, -1, 0);
            } else {
                foreach(Piece p in tree.Values) {
                    if(p.Kind != PieceKind.Pipe) continue;
                    for(int o = 0; o < 4; o++) {
                        Tile next = p.At.Step(o);
                        if(Inside(next)) push(state(new Crossing(next, o)), 0, -1, 0);
                    }
                }
            }
            // Der erste Weg muss ein offenes Rohr enthalten, sonst findet der naechste keinen Abzweig.
            int end = searchPipe(net, left.ContainsKey, tree, first && open > 1);
            if(end < 0) return false;
            List<Crossing> reached = left[end];
            foreach(int s in left.Where(kv => kv.Value == reached).Select(kv => kv.Key).ToList()) left.Remove(s);
            open--;
            if(trace(net, end, tree, belts: false) == -2) return false;
            first = false;
        }
        net.Pieces.AddRange(tree.Values);
        return true;
    }

    private int searchPipe(Net net, Func<int, bool> isGoal, Dictionary<Tile, Piece> tree, bool openRoot) {
        while(open.TryDequeue(out int s, out _)) {
            if(done[s]) continue;
            done[s] = true;
            if(isGoal(s)) return s;
            Tile t = tileOf(s);
            int d = s & 3, i = index(t);
            if(solid[i] || tree.ContainsKey(t)) continue;
            float here = best[s] + extra[i] + price(i);

            // Ein offenes Rohr verbindet sich nach allen vier Seiten.
            float sides = 0;
            bool allowed = true;
            for(int o = 0; o < 4 && allowed; o++) {
                int e = edge(t, o);
                if(e < 0) continue;
                int owner = edgeOwner[e - edgeH * area];
                if(owner != 0 && owner != net.Id) allowed = false;
                sides += price(e);
            }
            if(allowed) {
                for(int o = 0; o < 4; o++) {
                    if(o == Dir.Opposite(d)) continue;
                    Tile next = t.Step(o);
                    if(Inside(next)) push(state(new Crossing(next, o)), here + sides + 1.1f, s, (short)o);
                }
            }

            int back = edge(t, Dir.Opposite(d));
            if(back >= 0 && edgeOwner[back - edgeH * area] is int behind && behind != 0 && behind != net.Id) continue;
            if(openRoot && from[s] < 0) continue;
            int kind = (Dir.Horizontal(d) ? pipeTunnelH : pipeTunnelV) * area;
            if(net.Used.Contains(kind + i)) continue;
            // Ein Tunnel direkt am Anschluss ist eine Sackgasse fuer weitere Abzweige, deshalb etwas teurer.
            float tunnel = here + price(kind + i) + (back >= 0 ? price(back) : 0) + (from[s] < 0 ? 1f : 0);
            for(int k = 1; k <= pipeReach; k++) {
                Tile exit = t.Step(d, k), next = exit.Step(d);
                if(!Inside(exit) || !Inside(next)) break;
                int e = index(exit);
                if(net.Used.Contains(kind + e)) break;
                tunnel += price(kind + e);
                if(solid[e] || tree.ContainsKey(exit)) continue;
                int front = edge(exit, d);
                int owner = front < 0 ? 0 : edgeOwner[front - edgeH * area];
                if(owner != 0 && owner != net.Id) continue;
                push(state(new Crossing(next, d)),
                    tunnel + 2.2f + 0.2f * k + extra[e] + price(e) + (front < 0 ? 0 : price(front)), s, (short)(16 + k));
            }
        }
        return -1;
    }

    // --------------------------------------------------------------- Suche

    private int state(Crossing c) => index(c.At) * 4 + c.Dir;
    private Tile tileOf(int s) => new Tile((s >> 2) % Width, (s >> 2) / Width);

    private void begin(IEnumerable<Tile> goals, float costPerTile) {
        stamp++;
        open.Clear();
        perTile = costPerTile;
        (goalLeft, goalTop, goalRight, goalBottom) = (Width, Height, 0, 0);
        foreach(Tile t in goals) {
            goalLeft = Math.Min(goalLeft, t.X);
            goalTop = Math.Min(goalTop, t.Y);
            goalRight = Math.Max(goalRight, t.X);
            goalBottom = Math.Max(goalBottom, t.Y);
        }
    }

    private float remaining(int s) {
        int x = (s >> 2) % Width, y = (s >> 2) / Width;
        int dx = x < goalLeft ? goalLeft - x : x > goalRight ? x - goalRight : 0;
        int dy = y < goalTop ? goalTop - y : y > goalBottom ? y - goalBottom : 0;
        // Das Ziel selbst darf schon ein Tile weiter liegen als das Rechteck.
        return Math.Max(0, dx + dy - 1) * perTile;
    }

    private bool push(int s, float cost, int parent, short how) {
        if(seen[s] == stamp && best[s] <= cost) return false;
        seen[s] = stamp;
        best[s] = cost;
        from[s] = parent;
        move[s] = how;
        done[s] = false;
        open.Enqueue(s, cost + remaining(s));
        return true;
    }

    /// <summary>Legt den gefundenen Weg in den Baum. Rueckgabe: Startzustand, -2 wenn der Weg sich selbst kreuzt.</summary>
    private int trace(Net net, int end, Dictionary<Tile, Piece> tree, bool belts) {
        int s = end;
        while(from[s] >= 0) {
            int previous = from[s], d = previous & 3, how = move[s];
            Tile t = tileOf(previous);
            if(how < 4) {
                Piece piece = new Piece { Kind = belts ? PieceKind.Belt : PieceKind.Pipe, At = t, Dir = how, Entering = 1 << d };
                if(!tree.TryAdd(t, piece)) return selfCrossing(t);
                net.Used.Add(index(t));
                if(!belts) for(int o = 0; o < 4; o++) addEdge(net, t, o);
            } else {
                int k = how - 16;
                Tile exit = t.Step(d, k);
                Piece down = new Piece { Kind = belts ? PieceKind.BeltDown : PieceKind.PipeDown, At = t, Dir = belts ? d : Dir.Opposite(d), Entering = 1 << d };
                Piece up = new Piece { Kind = belts ? PieceKind.BeltUp : PieceKind.PipeDown, At = exit, Dir = d, Entering = 1 << d };
                if(!tree.TryAdd(t, down)) return selfCrossing(t);
                if(!tree.TryAdd(exit, up)) return selfCrossing(exit);
                net.Used.Add(index(t));
                net.Used.Add(index(exit));
                int kind = belts ? (Dir.Horizontal(d) ? beltTunnelH : beltTunnelV) : (Dir.Horizontal(d) ? pipeTunnelH : pipeTunnelV);
                for(int j = 0; j <= k; j++) {
                    // Zwei Tunnel desselben Wegs auf einer Linie wuerden sich falsch paaren.
                    if(!net.Used.Add(kind * area + index(t.Step(d, j)))) return selfCrossing(t);
                }
                if(!belts) {
                    addEdge(net, t, Dir.Opposite(d));
                    addEdge(net, exit, d);
                }
            }
            s = previous;
        }
        return s;
    }

    private int selfCrossing(Tile t) {
        crossedItself = true;
        history[index(t)] += 2;
        return -2;
    }

    private void addEdge(Net net, Tile t, int d) {
        int e = edge(t, d);
        if(e >= 0) net.Used.Add(e);
    }
}

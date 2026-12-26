using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Fdash.Analysis.Blueprints.Layout;

/// <summary>
/// Setzt N Maschinen eines Rezepts in den freien Teil eines City Blocks und schliesst sie an die Stationen an.
///
/// Die Maschinen stehen in Reihen wie in den von Hand gebauten Bloecken: bis zu zwei Belts auf jeder
/// Laengsseite, der ferne mit langen Inserter, zwei Zutaten teilen sich einen Belt mit je einer Spur. Diese
/// Muster sind fest; alles dazwischen (Stationen zu Reihen, Reihen untereinander, Rohre) verlegt der
/// <see cref="Router"/>. Probiert werden Drehungen, Abstaende und Reihenzahlen, bis eine Variante aufgeht.
/// </summary>
internal sealed class BlockLayouter {
    // Zwischen Gleisring und Baufeld bleiben Signale und Masten frei.
    private const int fieldLeft = 9, fieldTop = 9, fieldRight = 119, fieldBottom = 119;
    private const int rightZone = 89;
    private const int firstLane = 102;
    // Hinter Belts und Inserter-Tempo steckt immer etwas Leerlauf; mit dieser Reserve verhungert keine Maschine.
    // Beim Ablegen wartet ein Inserter zusaetzlich auf eine Luecke im vollen Belt.
    private const double inserterMargin = 0.8, outputMargin = 0.75;
    // Auf demselben Rechner laeuft meist auch der Spielserver.
    private static readonly int parallel = Math.Clamp(Environment.ProcessorCount / 3, 1, 4);

    private readonly LayoutRequest request;
    private readonly LayoutParts parts;
    private readonly Func<IReadOnlyList<Stop>, Ground> prepare;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly TimeSpan limit;
    private readonly CancellationToken cancel;

    /// <summary>
    /// Warum es nicht geht: too_many_solids | inserter_limit | too_many_stations | belt_limit | no_space | no_route |
    /// timeout. Gemeldet wird, woran die aussichtsreichste Variante gescheitert ist.
    /// </summary>
    public string? Failure { get; private set; }
    /// <summary>Wie weit die Versuche kamen, fuers Fehlersuchen.</summary>
    public Dictionary<string, int> Attempts { get; } = new Dictionary<string, int>();

    /// <param name="prepare">Stellt die Stationen in der genannten Reihenfolge auf (oberste zuerst) und meldet den freien Platz.</param>
    public BlockLayouter(LayoutRequest request, Func<IReadOnlyList<Stop>, Ground> prepare, TimeSpan limit, CancellationToken cancel) {
        this.request = request;
        this.parts = request.Parts;
        this.prepare = prepare;
        this.limit = limit;
        this.cancel = cancel;
    }

    /// <summary>Eine Moeglichkeit, die Reihen zu bauen.</summary>
    private sealed record Candidate(LinePlan Plan, MachineView View, SidePlan[] Sides, IReadOnlyList<int> Rows, Flow Flow,
        int Gap, int Aisle, bool Column, double Score);

    /// <summary>
    /// Wie die Mengen auf Haltestellen und Belts verteilt sind. Schafft ein Belt nicht alle Reihen, bekommt er
    /// einen oder mehrere Brueder ("Straenge"); jeder versorgt aufeinanderfolgende Reihen.
    /// </summary>
    /// <param name="Trunks">Straenge je Belt der Reihe.</param>
    /// <param name="Stops">Haltestellen je fester Ware; bei Zutaten teilt sich eine Haltestelle auf ganze Straenge auf.</param>
    private sealed record Flow(Dictionary<BeltLine, int> Trunks, Dictionary<LayoutWare, int> Stops) {
        public int TrunkOf(BeltLine line, int row, int rows) => row * Trunks[line] / rows;
    }

    /// <summary>Welche Inserter an einer Laengsseite einer Maschine sitzen.</summary>
    private sealed record SidePlan(List<(int Offset, BeltLine Line, string Inserter)> Inserters, List<int> Ports) {
        public bool Used => Inserters.Count > 0 || Ports.Count > 0;
    }

    /// <summary>Rechnet zwischen Reihe (u entlang, v quer) und Zelle um.</summary>
    private readonly record struct Frame(Tile Origin, int Along, int Across) {
        public Tile At(int u, int v) => Origin.Step(Along, u).Step(Across, v);
        public (int U, int V) Inverse(Tile t) {
            int dx = t.X - Origin.X, dy = t.Y - Origin.Y;
            return (dx * Dir.Dx[Along] + dy * Dir.Dy[Along], dx * Dir.Dx[Across] + dy * Dir.Dy[Across]);
        }
    }

    public LayoutResult? Solve() {
        List<LinePlan> plans = LinePlan.All(request);
        if(plans.Count == 0) {
            Failure = "too_many_solids";
            return null;
        }
        List<Candidate> candidates = plans.SelectMany(candidatesFor).OrderBy(c => c.Score).ToList();
        Dictionary<string, (IReadOnlyList<Stop> Stops, Ground Ground)> grounds = new Dictionary<string, (IReadOnlyList<Stop>, Ground)>();
        // Erst alle Varianten kurz anreissen: Die meisten gehen schnell auf oder gar nicht.
        foreach(int rounds in new[] { 12, 60 }) {
            foreach(Candidate[] batch in candidates.Chunk(parallel)) {
                cancel.ThrowIfCancellationRequested();
                if(clock.Elapsed > limit) {
                    Failure = "timeout";
                    return null;
                }
                List<(Candidate Candidate, IReadOnlyList<Stop> Stops, Ground Ground)> jobs = new List<(Candidate, IReadOnlyList<Stop>, Ground)>();
                foreach(Candidate c in batch) {
                    List<Stop> stops = stationOrder(c);
                    string key = string.Join("|", stops.Select(s => s.Ware.Key));
                    if(!grounds.TryGetValue(key, out (IReadOnlyList<Stop> Stops, Ground Ground) g)) grounds[key] = g = (stops, prepare(stops));
                    jobs.Add((c, g.Stops, g.Ground));
                }
                // Der beste Treffer zaehlt, nicht der schnellste: Gleicher Auftrag, gleicher Block.
                LayoutResult?[] results = new LayoutResult?[jobs.Count];
                Parallel.For(0, jobs.Count, i => results[i] = build(jobs[i].Candidate, jobs[i].Stops, jobs[i].Ground, rounds));
                LayoutResult? result = results.FirstOrDefault(r => r != null);
                if(result != null) return result;
            }
            if(!Attempts.ContainsKey("no_route")) break;
        }
        foreach(string reason in new[] { "no_route", "no_power", "no_drain_space", "no_space", "too_many_stations", "belt_limit", "inserter_limit" }) {
            if(!Attempts.ContainsKey(reason)) continue;
            Failure = reason == "no_power" ? "no_route" : reason == "no_drain_space" ? "no_space" : reason;
            return null;
        }
        Failure = "no_space";
        return null;
    }

    private void count(string what) {
        lock(Attempts) Attempts[what] = Attempts.GetValueOrDefault(what) + 1;
    }

    /// <summary>
    /// Reihenfolge der Stationen von oben nach unten: Lieferungen, Fluide, feste Zutaten. Paare fuer einen
    /// gemeinsamen Belt stehen untereinander, dann trifft er sich ohne Kreuzung.
    /// </summary>
    private List<Stop> stationOrder(Candidate c) {
        List<Stop> order = new List<Stop>();
        foreach(LayoutWare w in request.Wares.Where(w => w.Output && w.Station)) {
            int count = w.Fluid ? 1 : c.Flow.Stops[w];
            for(int i = 0; i < count; i++) order.Add(new Stop(w, i));
        }
        order.AddRange(request.Wares.Where(w => !w.Output && w.Fluid && w.Station).Select(w => new Stop(w, 0)));
        // Der unterste Belt der Reihe bekommt die linke Fahrspur, also die obere Station.
        List<BeltLine> inputs = c.Plan.Lines.Where(l => !l.Output)
            .OrderByDescending(l => l.Side).ThenByDescending(l => l.Side == 1 ? l.Far : !l.Far).ToList();
        for(int i = 0; i < c.Rows.Count; i++) {
            foreach(BeltLine line in inputs) {
                foreach(LayoutWare w in line.Wares) if(i < c.Flow.Stops[w]) order.Add(new Stop(w, i));
            }
        }
        return order;
    }

    /// <summary>Maschinen des am staerksten belasteten von n Straengen.</summary>
    private static int mostMachines(IReadOnlyList<int> rows, int n) {
        int[] load = new int[n];
        for(int r = 0; r < rows.Count; r++) load[r * n / rows.Count] += rows[r];
        return load.Max();
    }

    /// <summary>Teilt die Mengen auf Straenge und Haltestellen auf; null, wenn die Reihen dafuer nicht reichen.</summary>
    private Flow? flowFor(LinePlan plan, IReadOnlyList<int> rows) {
        int heaviest(int n) => mostMachines(rows, n);
        Flow flow = new Flow(new Dictionary<BeltLine, int>(), new Dictionary<LayoutWare, int>());
        foreach(BeltLine line in plan.Lines) {
            double most = line.Wares.Max(w => w.PerMachine), capacity = line.Capacity(parts) + 1e-6;
            int trunks = Enumerable.Range(1, rows.Count).FirstOrDefault(n => heaviest(n) * most <= capacity);
            if(trunks == 0) return null;
            if(line.Output && !line.Wares[0].Station) {
                flow.Stops[line.Wares[0]] = 0;
            } else if(line.Output) {
                // An eine Lieferstation passen zwei Straenge, je Spur einer.
                int stops = 0;
                for(int n = trunks; n <= rows.Count && stops == 0; n++) {
                    foreach(int each in new[] { 2, 1 }) {
                        if(n % each != 0 || heaviest(n / each) * most > parts.StationPerSecond + 1e-6) continue;
                        (trunks, stops) = (n, n / each);
                        break;
                    }
                }
                if(stops == 0) return null;
                flow.Stops[line.Wares[0]] = stops;
            } else {
                foreach(LayoutWare w in line.Wares) {
                    flow.Stops[w] = Enumerable.Range(1, trunks).First(n => n == trunks
                        || trunks % n == 0 && heaviest(n) * w.PerMachine <= parts.StationPerSecond + 1e-6);
                }
            }
            flow.Trunks[line] = trunks;
        }
        return flow;
    }

    // --------------------------------------------------------------- Varianten

    private IEnumerable<Candidate> candidatesFor(LinePlan plan) {
        foreach(MachineView view in request.Views) {
            foreach(bool column in new[] { false, true }) {
                int along = column ? Dir.North : Dir.West, across = column ? Dir.East : Dir.South;
                int length = column ? view.Height : view.Width, depth = column ? view.Width : view.Height;
                SidePlan? a = side(plan, view, column, 0), b = side(plan, view, column, 1);
                if(a == null || b == null) {
                    count("inserter_limit");
                    continue;
                }
                // Anschluesse an den Stirnseiten brauchen Platz zwischen den Maschinen.
                int ends = view.Ports.Count(p => p.Fluid != null && p == keyPort(view, p.Group) && (p.Dir == along || p.Dir == Dir.Opposite(along)));
                int crowdedSides = Math.Max(0, a.Ports.Count - 1) + Math.Max(0, b.Ports.Count - 1);
                int fluids = request.Wares.Count(w => w.Fluid);
                for(int gap = ends > 0 || mixes(view, column) ? 1 : 0; gap <= 4; gap++) {
                    int perField = ((column ? fieldBottom - fieldTop : firstLane - 4 - fieldLeft) + 1 + gap) / (length + gap);
                    if(perField < 1) continue;
                    int needed = (request.Machines + perField - 1) / perField, found = 0;
                    for(int rows = needed; rows <= Math.Min(8, request.Machines) && found < 2; rows++) {
                        if(column && rows > 1) break;
                        // Gleichmaessig verteilt, die unteren Reihen tragen den Rest.
                        List<int> machines = Enumerable.Range(0, rows).Select(r => (request.Machines + rows - 1 - r) / rows).ToList();
                        Flow? flow = flowFor(plan, machines);
                        if(flow == null) {
                            count("belt_limit");
                            continue;
                        }
                        int stations = request.Wares.Count(w => w.Fluid && w.Station) + flow.Stops.Values.Sum();
                        if(stations > StationBlockBuilder.MaxStations) {
                            count("too_many_stations");
                            continue;
                        }
                        found++;
                        for(int aisle = 0; aisle < 3; aisle++) {
                            int space = aisle * 2 + (fluids > 0 ? 1 : 0);
                            if(rows == 1 && aisle > 1) continue;
                            double score = rows * 8 + gap * 1.5 + aisle * 3 + ends * 4 + crowdedSides * 3 + (column ? 30 : 0)
                                + plan.Lines.Count(l => l.Far) * 2 + plan.Lines.Count(l => l.Wares.Count > 1) * 2
                                + (rows - needed) * 6 + stations * 5 + depth * 0.1;
                            yield return new Candidate(plan, view, new[] { a, b }, machines, flow, gap, space, column, score);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Ob zwei Maschinen Wand an Wand verschiedene Fluids mischen: Gegenueberliegende Anschluesse verbinden sich
    /// auch ohne Rohr dazwischen.
    /// </summary>
    private static bool mixes(MachineView view, bool column) {
        int one = column ? Dir.South : Dir.East;
        return view.Ports.Where(p => p.Dir == one && p.Fluid != null).Any(p => view.Ports.Any(q =>
            q.Dir == Dir.Opposite(one) && q.Fluid != null && q.Fluid != p.Fluid && (column ? q.X == p.X : q.Y == p.Y)));
    }

    /// <summary>Verteilt die Inserter einer Laengsseite auf die Tiles der Maschine; null, wenn sie nicht hinpassen.</summary>
    private SidePlan? side(LinePlan plan, MachineView view, bool column, int side) {
        int along = column ? Dir.North : Dir.West, across = column ? Dir.East : Dir.South;
        int length = column ? view.Height : view.Width;
        int facing = side == 0 ? Dir.Opposite(across) : across;
        List<int> ports = new List<int>(), spare = new List<int>();
        foreach(MachinePort p in view.Ports) {
            if(p.Fluid == null || p.Dir != facing) continue;
            (p == keyPort(view, p.Group) ? ports : spare).Add(offset(p, view, column));
        }

        List<(BeltLine Line, string Inserter)> wanted = new List<(BeltLine, string)>();
        foreach(BeltLine line in plan.Lines.Where(l => l.Side == side)) {
            InserterKind kind = line.Far ? parts.LongInserter : parts.Inserter;
            int count = inserters(line, kind);
            if(!line.Far && count > 1 && parts.FastInserter != null) {
                kind = parts.FastInserter;
                count = inserters(line, kind);
            }
            for(int i = 0; i < count; i++) wanted.Add((line, kind.Name));
        }
        List<int> free = Enumerable.Range(0, length).Except(ports).ToList();
        if(wanted.Count > free.Count) return null;

        // Neben einem Anschluss muss ein Rohr in den Boden gehen koennen, deshalb weit weg davon anfangen;
        // sonst mittig, damit die Masten zwischen zwei Maschinen beide erreichen.
        List<int> chosen = free
            .OrderBy(o => spare.Contains(o) ? 1 : 0)
            .ThenByDescending(o => ports.Count == 0 ? 3 : Math.Min(3, ports.Min(p => Math.Abs(p - o))))
            .ThenBy(o => Math.Abs(o - (length - 1) / 2.0)).Take(wanted.Count).OrderBy(o => o).ToList();
        List<(int, BeltLine, string)> placed = new List<(int, BeltLine, string)>();
        for(int i = 0; i < wanted.Count; i++) placed.Add((chosen[i], wanted[i].Line, wanted[i].Inserter));
        return new SidePlan(placed, ports);
    }

    // Der Anschluss einer Box, der auf jeden Fall erreichbar bleibt.
    private static MachinePort keyPort(MachineView view, int group) => view.Ports.First(p => p.Group == group);

    private static int inserters(BeltLine line, InserterKind kind) =>
        Math.Max(1, (int)Math.Ceiling(line.PerMachine / (kind.PerSecond * (line.Output ? outputMargin : inserterMargin)) - 1e-6));

    // Abstand eines Anschlusses vom zufuehrungsseitigen Rand der Maschine, entlang der Reihe.
    private static int offset(MachinePort p, MachineView view, bool column) => column ? view.Height - 1 - p.Y : view.Width - 1 - p.X;

    // --------------------------------------------------------------- Bauen

    private LayoutResult? build(Candidate c, IReadOnlyList<Stop> stops, Ground ground, int rounds) {
        LayoutResult result = new LayoutResult {
            Rows = c.Rows.Count,
            Stops = stops,
            Variant = $"{c.Plan.Name} dir{c.View.Direction}{(c.View.Mirror ? "m" : "")} rows{c.Rows.Count} gap{c.Gap} aisle{c.Aisle}{(c.Column ? " column" : "")}"
        };
        Router router = new Router(parts.BeltReach, parts.PipeReach);
        for(int x = 0; x < Router.Size; x++) {
            for(int y = 0; y < Router.Size; y++) {
                bool field = x >= fieldLeft && x <= fieldRight && y >= fieldTop && y <= fieldBottom && (y <= ground.TopLimit || x >= rightZone);
                if(!field || ground.Taken[x, y]) router.Block(new Tile(x, y));
            }
        }

        int along = c.Column ? Dir.North : Dir.West, across = c.Column ? Dir.East : Dir.South;
        int length = c.Column ? c.View.Height : c.View.Width, depth = c.Column ? c.View.Width : c.View.Height;
        int[] margin = { 0, 0 };
        for(int s = 0; s < 2; s++) {
            margin[s] = c.Plan.At(s, true) != null ? 3 : c.Plan.At(s, false) != null ? 2 : c.Sides[s].Used ? 1 : 0;
        }
        int stripDepth = margin[0] + depth + margin[1];
        int stripLength = c.Rows[0] * length + (c.Rows[0] - 1) * c.Gap;

        List<Frame> frames = new List<Frame>();
        if(c.Column) {
            // Neben den Stationen: die Belts kommen von unten, das Produkt geht oben hinaus.
            int left = fieldRight - stripDepth + 1;
            int bottom = Math.Min(fieldBottom - 6, fieldTop + 4 + stripLength + 8);
            if(left < firstLane || stripLength > bottom - fieldTop - 3) {
                count("no_space");
                return null;
            }
            frames.Add(new Frame(new Tile(left, bottom), along, across));
        } else {
            int right = firstLane - 4;
            int y = ground.TopLimit + 1 - c.Aisle;
            for(int r = 0; r < c.Rows.Count; r++) {
                y -= stripDepth;
                frames.Add(new Frame(new Tile(right, y), along, across));
                y -= c.Aisle;
            }
            if(y + c.Aisle < fieldTop || stripLength > right - fieldLeft + 1) {
                count("no_space");
                return null;
            }
        }

        List<Net> nets = new List<Net>();
        Net netOf(string name, NetKind kind) {
            Net? net = nets.FirstOrDefault(n => n.Name == name);
            if(net == null) {
                net = new Net { Id = nets.Count + 1, Name = name, Kind = kind };
                nets.Add(net);
            }
            return net;
        }
        // Rohre zuerst anlegen, die Station ist ihre erste Quelle.
        foreach(LayoutWare w in request.Wares.Where(w => w.Fluid)) {
            Net net = netOf(w.Key, NetKind.Pipe);
            if(!w.Station) continue;
            Terminal t = ground.Terminals.First(t => t.Stop.Ware == w);
            net.Ports.Add(new List<Crossing> { new Crossing(t.At, Dir.East) });
            router.OwnEdge(t.At, Dir.East, net.Id);
        }

        List<(Tile From, Tile To)> consumers = new List<(Tile, Tile)>();
        HashSet<Tile> keepFree = new HashSet<Tile>();
        HashSet<Tile> goodPole = new HashSet<Tile>();
        for(int row = 0; row < frames.Count; row++) {
            Frame f = frames[row];
            int here = c.Rows[row];
            int lastU = here * length + (here - 1) * c.Gap - 1;
            for(int m = 0; m < here; m++) {
                int u0 = m * (length + c.Gap);
                placeMachine(c, f, u0, margin[0], router, result, consumers, netOf, keepFree);
            }
            for(int s = 0; s < 2; s++) {
                int v = s == 0 ? margin[0] - 1 : margin[0] + depth;
                if(margin[s] == 0) continue;
                for(int u = -1; u <= lastU + 1; u++) goodPole.Add(f.At(u, v));
                foreach(bool far in new[] { false, true }) {
                    BeltLine? line = c.Plan.At(s, far);
                    if(line == null) continue;
                    string key = keyOf(line, c.Flow.TrunkOf(line, row, frames.Count));
                    placeRowBelt(c, f, line, key, s, margin[0], depth, length, here, router, result, netOf);
                }
            }
        }

        if(!merges(c, ground, router, result, netOf)) {
            count("no_space");
            return null;
        }
        // Links von den Reihen bleibt frei, damit der Benutzer sie dort verlaengern kann.
        foreach(Frame f in frames) {
            for(int u = stripLength; ; u++) {
                if(!Router.Inside(f.At(u, 0)) || c.Column) break;
                for(int v = 0; v < stripDepth; v++) {
                    keepFree.Add(f.At(u, v));
                    router.Discourage(f.At(u, v), 1.5f);
                }
            }
        }
        List<Tile> modulePoles = new List<Tile>();
        if(!placeDrains(c, frames[0], router, result, keepFree, modulePoles, netOf)) {
            count("no_drain_space");
            return null;
        }
        List<Tile>? poles = placePoles(router, consumers, keepFree, goodPole);
        if(poles == null) {
            count("no_power");
            return null;
        }
        foreach(Tile t in poles) router.Block(t);

        nets.RemoveAll(n => n.Empty);
        if(!router.Route(nets, rounds, () => clock.Elapsed > limit || cancel.IsCancellationRequested)) {
            count("no_route");
            count("stuck " + router.Stuck);
            return null;
        }
        foreach(Net net in nets) foreach(Piece p in net.Pieces) emit(result, p);
        if(!connectPoles(router, poles, modulePoles, ground.Poles)) {
            count("no_power");
            return null;
        }
        foreach(Tile t in poles) result.Entities.Add(single(parts.Pole, t, 0));
        return result;
    }

    private void placeMachine(Candidate c, Frame f, int u0, int v0, Router router, LayoutResult result,
            List<(Tile, Tile)> consumers, Func<string, NetKind, Net> netOf, HashSet<Tile> keepFree) {
        int length = c.Column ? c.View.Height : c.View.Width, depth = c.Column ? c.View.Width : c.View.Height;
        Tile a = f.At(u0, v0), b = f.At(u0 + length - 1, v0 + depth - 1);
        Tile corner = new Tile(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y));
        for(int x = 0; x < c.View.Width; x++) for(int y = 0; y < c.View.Height; y++) router.Block(new Tile(corner.X + x, corner.Y + y));
        JsonObject extra = request.MachineExtra?.DeepClone().AsObject() ?? new JsonObject();
        if(request.Recipe != null) extra["recipe"] = request.Recipe;
        if(c.View.Mirror) extra["mirror"] = true;
        result.Entities.Add(new LayoutEntity(request.Building, corner.X + c.View.Width / 2.0, corner.Y + c.View.Height / 2.0, c.View.Direction * 4, extra));
        consumers.Add((corner, new Tile(corner.X + c.View.Width - 1, corner.Y + c.View.Height - 1)));

        Dictionary<int, List<Crossing>> groups = new Dictionary<int, List<Crossing>>();
        foreach(MachinePort p in c.View.Ports) {
            Tile outside = new Tile(corner.X + p.X, corner.Y + p.Y);
            if(p.Fluid == null) {
                router.ForbidEdge(outside, p.Dir);
                continue;
            }
            Net net = netOf((p.Output ? "deliver:" : "request:") + p.Fluid, NetKind.Pipe);
            if(!groups.TryGetValue(p.Group, out List<Crossing>? group)) {
                groups[p.Group] = group = new List<Crossing>();
                net.Ports.Add(group);
            }
            group.Add(new Crossing(outside, p.Dir));
            router.OwnEdge(outside, p.Dir, net.Id);
            // Liegt ein zweiter Anschluss derselben Box woanders, darf hier auch ein Mast stehen.
            if(p == keyPort(c.View, p.Group)) for(int i = 0; i < 2; i++) keepFree.Add(outside.Step(p.Dir, i));
        }

        for(int s = 0; s < 2; s++) {
            int v = s == 0 ? v0 - 1 : v0 + depth;
            int away = s == 0 ? Dir.Opposite(f.Across) : f.Across;
            foreach((int o, BeltLine line, string name) in c.Sides[s].Inserters) {
                Tile t = f.At(u0 + o, v);
                router.Block(t);
                // Im Blueprint zeigt ein Inserter dorthin, wo er greift.
                int grab = line.Output ? Dir.Opposite(away) : away;
                JsonObject? filter = null;
                if(line.Output && c.Plan.Lines.Count(l => l.Output) > 1) {
                    filter = new JsonObject {
                        ["use_filters"] = true,
                        ["filters"] = new JsonArray(new JsonObject { ["index"] = 1, ["name"] = line.Wares[0].Name, ["quality"] = "normal", ["comparator"] = "=" })
                    };
                }
                result.Entities.Add(single(name, t, grab, filter));
                consumers.Add((t, t));
            }
        }
    }

    /// <summary>Der gerade Belt vor den Maschinen; seine Anbindung wird Ziel oder Quelle eines Netzes.</summary>
    private void placeRowBelt(Candidate c, Frame f, BeltLine line, string key, int side, int v0, int depth, int length, int machines,
            Router router, LayoutResult result, Func<string, NetKind, Net> netOf) {
        int distance = line.Far ? 3 : 2;
        int v = side == 0 ? v0 - distance : v0 + depth - 1 + distance;
        List<int> offsets = c.Sides[side].Inserters.Where(i => i.Line == line).Select(i => i.Offset).ToList();
        int last = (machines - 1) * (length + c.Gap) + offsets.Max(), first = offsets.Min();
        // In der Spalte neben den Stationen laeuft das Produkt oben hinaus, dort liegt seine Station.
        bool outward = line.Output && c.Column;
        int dir = line.Output && !outward ? Dir.Opposite(f.Along) : f.Along;
        int from = outward ? first : -1, to = outward ? machines * (length + c.Gap) : last;
        for(int u = from; u <= to; u++) {
            Tile t = f.At(u, v);
            router.Block(t);
            result.Entities.Add(single(parts.Belt, t, dir));
        }
        if(line.Output) {
            Tile end = outward ? f.At(to + 1, v) : f.At(from - 1, v);
            netOf(key, NetKind.BeltMerge).Sources.Add(new Crossing(end, dir));
        } else {
            netOf(key, NetKind.BeltFan).Goals.Add(BeltGoal.Into(f.At(from, v), dir));
            // Was hier laege, wuerde vom Ende des Belts beladen.
            router.Block(f.At(to + 1, v));
        }
    }

    private static string keyOf(BeltLine line, int trunk) => $"{(line.Output ? "deliver" : "line")}:{line.Name}#{trunk}";

    /// <summary>
    /// Verbindet die Stationen mit den Belts der Reihen. Teilen sich zwei Waren einen Belt, laufen sie von links
    /// und rechts auf dasselbe Tile; so bekommt jede genau eine Spur. Genauso fuellen zwei Straenge eines Produkts
    /// beide Spuren vor der Lieferstation.
    /// </summary>
    private bool merges(Candidate c, Ground ground, Router router, LayoutResult result, Func<string, NetKind, Net> netOf) {
        Tile terminal(LayoutWare ware, int index) => ground.Terminals.First(t => t.Stop.Ware == ware && t.Stop.Index == index).At;
        bool meet(Tile at, int heading) {
            // Dahinter darf nichts liegen, sonst waere es kein reines Einfaedeln von den Seiten mehr.
            Tile behind = at.Step(Dir.Opposite(heading));
            if(router.IsBlocked(at) || router.IsBlocked(behind)) return false;
            router.Block(at);
            router.Block(behind);
            result.Entities.Add(single(parts.Belt, at, heading));
            return true;
        }

        foreach(BeltLine line in c.Plan.Lines.Where(l => l.Output)) {
            int trunks = c.Flow.Trunks[line], stops = c.Flow.Stops[line.Wares[0]];
            for(int i = 0; i < stops; i++) {
                Tile inlet = terminal(line.Wares[0], i);
                BeltGoal entrance = BeltGoal.Into(inlet, Dir.West);
                if(line.Wares[0].Drains.Count > 0) {
                    // Der Splitter bedient zuerst die Station; erst wenn sie voll ist, geht der Rest nach Sueden weg.
                    Tile split = inlet.Step(Dir.East, 3), spill = split.Step(Dir.South).Step(Dir.West);
                    foreach(Tile t in new[] { split, split.Step(Dir.South), inlet.Step(Dir.East), inlet.Step(Dir.East, 2) }) {
                        if(router.IsBlocked(t)) return false;
                        router.Block(t);
                    }
                    result.Entities.Add(single(parts.Belt, inlet.Step(Dir.East), Dir.West));
                    result.Entities.Add(single(parts.Belt, inlet.Step(Dir.East, 2), Dir.West));
                    result.Entities.Add(new LayoutEntity(parts.Splitter, split.X + 0.5, split.Y + 1, Dir.West * 4, new JsonObject { ["output_priority"] = "right" }));
                    netOf(spillKey(line.Wares[0], i), NetKind.BeltFan).Sources.Add(new Crossing(spill, Dir.West));
                    inlet = split;
                    // In einen Splitter kommt man nur von hinten.
                    entrance = new BeltGoal(split, 1 << Dir.West);
                }
                if(trunks == stops) {
                    netOf(keyOf(line, i), NetKind.BeltMerge).Goals.Add(entrance);
                    continue;
                }
                Tile at = inlet.Step(Dir.East);
                if(!meet(at, Dir.West)) return false;
                netOf(keyOf(line, 2 * i), NetKind.BeltMerge).Goals.Add(new BeltGoal(at, 1 << Dir.South));
                netOf(keyOf(line, 2 * i + 1), NetKind.BeltMerge).Goals.Add(new BeltGoal(at, 1 << Dir.North));
            }
        }

        int lane = c.Column ? rightZone + 2 : firstLane + 2 * c.Plan.Lines.Where(l => l.Output).Sum(l => c.Flow.Trunks[l]);
        // Nach oben geht es auf Hoehe der oberen Station zusammen, nach unten auf Hoehe der unteren.
        int up = c.Column ? Dir.South : Dir.North;
        foreach((BeltLine line, int trunk) in c.Plan.Lines.Where(l => !l.Output)
            .SelectMany(l => Enumerable.Range(0, c.Flow.Trunks[l]).Select(t => (l, t)))
            .OrderBy(x => terminal(x.l.Wares[0], stopOf(x.l, x.l.Wares[0], x.t)).Y).ToList()) {
            Net net = netOf(keyOf(line, trunk), NetKind.BeltFan);
            Net feed(LayoutWare w) {
                int stop = stopOf(line, w, trunk);
                Net f = netOf($"feed:{w.Name}#{stop}", NetKind.BeltFan);
                if(f.Sources.Count == 0) f.Sources.Add(new Crossing(terminal(w, stop), Dir.East));
                return f;
            }
            if(line.Wares.Count == 1) {
                // Der Strang ist nur ein Stueck des Belts, der an der Station anfaengt.
                feed(line.Wares[0]).Goals.AddRange(net.Goals);
                net.Goals.Clear();
                lane += 1;
                continue;
            }
            List<LayoutWare> wares = line.Wares.OrderBy(w => terminal(w, stopOf(line, w, trunk)).Y).ToList();
            Tile at = new Tile(lane, terminal(wares[c.Column ? 1 : 0], stopOf(line, wares[c.Column ? 1 : 0], trunk)).Y);
            lane += 3;
            if(!meet(at, up)) return false;
            net.Sources.Add(new Crossing(at.Step(up), up));
            for(int i = 0; i < 2; i++) feed(wares[i]).Goals.Add(new BeltGoal(at, 1 << (i == (c.Column ? 1 : 0) ? Dir.East : Dir.West)));
        }
        return true;

        int stopOf(BeltLine line, LayoutWare w, int trunk) => trunk * c.Flow.Stops[w] / c.Flow.Trunks[line];
    }

    // --------------------------------------------------------------- Nebenprodukte

    private static string spillKey(LayoutWare w, int index) => $"spill:{w.Name}#{index}";

    /// <summary>Stellt die Verbrenner und Entlueftungen auf und haengt sie an die Netze ihrer Ware.</summary>
    private bool placeDrains(Candidate c, Frame row, Router router, LayoutResult result, HashSet<Tile> keepFree,
            List<Tile> poles, Func<string, NetKind, Net> netOf) {
        foreach(LayoutWare w in request.Wares.Where(w => w.Drains.Count > 0)) {
            BeltLine? line = c.Plan.Lines.FirstOrDefault(l => l.Output && l.Wares[0] == w);
            int feeds = w.Fluid ? 1 : w.Station ? c.Flow.Stops[w] : c.Flow.Trunks[line!];
            for(int i = 0; i < feeds; i++) {
                double load = w.PerMachine * (w.Fluid ? request.Machines : mostMachines(c.Rows, feeds));
                List<DrainModule> modules = w.Drains.Where(d => d.PerSecond >= load).ToList();
                int count = 1;
                if(modules.Count == 0) {
                    // Mehrere Entlueftungen haengen einfach am selben Rohr; ein Belt endet dagegen an einer Anlage.
                    if(!w.Fluid) return false;
                    modules.Add(w.Drains[^1]);
                    count = (int)Math.Ceiling(load / modules[0].PerSecond);
                }
                Net net = netOf(w.Fluid ? w.Key : w.Station ? spillKey(w, i) : keyOf(line!, i), w.Station ? NetKind.BeltFan : NetKind.BeltMerge);
                for(int n = 0; n < count; n++) {
                    Tile near = net.Sources.Count > 0 ? net.Sources[0].At : net.Ports.Count > 0 ? net.Ports[^1][0].At : row.At(0, 0);
                    DrainModule? module = null;
                    Tile? corner = null;
                    foreach(DrainModule m in modules) {
                        corner = findSpot(router, module = m, near, keepFree);
                        if(corner != null) break;
                    }
                    if(corner == null) return false;
                    Tile at = corner.Value;
                    int first = result.Entities.Count;
                    foreach(LayoutWire e in module!.Wires) result.Wires.Add(new LayoutWire(first + e.A, e.PortA, first + e.B, e.PortB));
                    for(int x = 0; x < module.Width; x++) for(int y = 0; y < module.Height; y++) router.Block(new Tile(at.X + x, at.Y + y));
                    foreach(LayoutEntity e in module.Entities) {
                        result.Entities.Add(e with { X = e.X + at.X, Y = e.Y + at.Y });
                        if(e.Name == parts.Pole) poles.Add(new Tile(at.X + (int)Math.Floor(e.X), at.Y + (int)Math.Floor(e.Y)));
                    }
                    Tile port = new Tile(at.X + module.Port.X, at.Y + module.Port.Y);
                    if(w.Fluid) {
                        net.Ports.Add(new List<Crossing> { new Crossing(port, module.PortDir) });
                        router.OwnEdge(port, module.PortDir, net.Id);
                        keepFree.Add(port);
                    } else {
                        net.Goals.Add(BeltGoal.Into(port, module.PortDir));
                    }
                }
            }
        }
        return true;
    }

    /// <summary>Der naechste freie Platz mit einem Tile Luft ringsum; die Fahrspuren am rechten Rand moeglichst nicht.</summary>
    private static Tile? findSpot(Router router, DrainModule module, Tile near, HashSet<Tile> keepFree) {
        int[,] sum = new int[Router.Size + 1, Router.Size + 1];
        for(int x = 0; x < Router.Size; x++) {
            for(int y = 0; y < Router.Size; y++) {
                Tile t = new Tile(x, y);
                sum[x + 1, y + 1] = sum[x, y + 1] + sum[x + 1, y] - sum[x, y] + (router.IsBlocked(t) || keepFree.Contains(t) ? 1 : 0);
            }
        }
        Tile? best = null;
        double bestCost = double.MaxValue;
        for(int x = 1; x + module.Width < Router.Size; x++) {
            for(int y = 1; y + module.Height < Router.Size; y++) {
                int x2 = x + module.Width + 1, y2 = y + module.Height + 1;
                if(sum[x2, y2] - sum[x - 1, y2] - sum[x2, y - 1] + sum[x - 1, y - 1] > 0) continue;
                double cost = Math.Abs(x + module.Port.X - near.X) + Math.Abs(y + module.Port.Y - near.Y);
                if(x2 > firstLane - 3 && x < firstLane + 8) cost += 25;
                if(cost >= bestCost) continue;
                bestCost = cost;
                best = new Tile(x, y);
            }
        }
        return best;
    }

    // --------------------------------------------------------------- Strom

    /// <summary>
    /// Waehlt so viele Masten, dass jeder Verbraucher versorgt ist: immer den, der am meisten Neues abdeckt.
    /// Am liebsten in der Inserter-Zeile oder zwischen zwei Maschinen, denn alles andere steht den Rohren im Weg.
    /// </summary>
    private List<Tile>? placePoles(Router router, List<(Tile From, Tile To)> consumers, HashSet<Tile> keepFree, HashSet<Tile> good) {
        Dictionary<Tile, List<int>> covers = new Dictionary<Tile, List<int>>();
        for(int i = 0; i < consumers.Count; i++) {
            (Tile from, Tile to) = consumers[i];
            for(int x = from.X - parts.PoleCover; x <= to.X + parts.PoleCover; x++) {
                for(int y = from.Y - parts.PoleCover; y <= to.Y + parts.PoleCover; y++) {
                    Tile t = new Tile(x, y);
                    if(router.IsBlocked(t) || keepFree.Contains(t)) continue;
                    if(!covers.TryGetValue(t, out List<int>? list)) covers[t] = list = new List<int>();
                    list.Add(i);
                }
            }
        }
        List<Tile> poles = new List<Tile>();
        HashSet<int> open = Enumerable.Range(0, consumers.Count).ToHashSet();
        while(open.Count > 0) {
            Tile pick = default;
            double best = 0;
            foreach((Tile t, List<int> list) in covers) {
                int fresh = 0;
                foreach(int i in list) if(open.Contains(i)) fresh++;
                if(fresh == 0) continue;
                double score = fresh + (good.Contains(t) ? 0.9 : 0);
                for(int d = 0; d < 4; d++) if(keepFree.Contains(t.Step(d))) score -= 0.45;
                if(poles.Count > 0 && poles.Any(p => reach(p, t) <= parts.PoleReach)) score += 0.3;
                if(score > best || (score == best && (t.X, t.Y).CompareTo((pick.X, pick.Y)) < 0)) {
                    best = score;
                    pick = t;
                }
            }
            if(best <= 0) return null;
            poles.Add(pick);
            open.ExceptWith(covers[pick]);
            covers.Remove(pick);
        }
        return poles;
    }

    private static double reach(Tile a, Tile b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>Ergaenzt Masten, bis alle mit dem Netz der Stationen verbunden sind.</summary>
    /// <param name="modules">Masten, die schon mit einem Baustein gesetzt sind.</param>
    private bool connectPoles(Router router, List<Tile> poles, List<Tile> modules, IReadOnlyList<(double X, double Y)> station) {
        List<Tile> grid = station.Select(p => new Tile((int)Math.Floor(p.X), (int)Math.Floor(p.Y))).ToList();
        HashSet<Tile> connected = grid.ToHashSet();
        List<Tile> open = poles.Concat(modules).ToList();
        for(int guard = 0; open.Count > 0 && guard < 400; guard++) {
            Tile? near = null;
            Tile nearFrom = default;
            double distance = double.MaxValue;
            foreach(Tile p in open) {
                foreach(Tile q in connected) {
                    double d = reach(p, q);
                    if(d >= distance) continue;
                    (near, nearFrom, distance) = (p, q, d);
                }
            }
            if(distance <= parts.PoleReach) {
                connected.Add(near!.Value);
                open.Remove(near.Value);
                continue;
            }
            // Ein Zwischenmast so weit wie moeglich in Richtung des naechsten noch getrennten Masts.
            Tile? relay = null;
            double rest = distance;
            int r = (int)parts.PoleReach;
            for(int dx = -r; dx <= r; dx++) {
                for(int dy = -r; dy <= r; dy++) {
                    Tile t = new Tile(nearFrom.X + dx, nearFrom.Y + dy);
                    if(reach(t, nearFrom) > parts.PoleReach || !router.IsFree(t)) continue;
                    double d = reach(t, near!.Value);
                    if(d >= rest - 0.5) continue;
                    (relay, rest) = (t, d);
                }
            }
            if(relay == null) return false;
            router.Block(relay.Value);
            poles.Add(relay.Value);
            connected.Add(relay.Value);
        }
        return open.Count == 0;
    }

    // --------------------------------------------------------------- Ausgabe

    private static LayoutEntity single(string name, Tile t, int dir, JsonObject? extra = null) =>
        new LayoutEntity(name, t.X + 0.5, t.Y + 0.5, dir * 4, extra);

    private void emit(LayoutResult result, Piece p) {
        switch(p.Kind) {
            case PieceKind.Belt:
                result.Entities.Add(single(parts.Belt, p.At, p.Dir));
                break;
            case PieceKind.BeltDown:
                result.Entities.Add(single(parts.Underground, p.At, p.Dir, new JsonObject { ["type"] = "input" }));
                break;
            case PieceKind.BeltUp:
                result.Entities.Add(single(parts.Underground, p.At, p.Dir, new JsonObject { ["type"] = "output" }));
                break;
            case PieceKind.Splitter:
                result.Entities.Add(new LayoutEntity(parts.Splitter, (p.At.X + p.Side.X) / 2.0 + 0.5, (p.At.Y + p.Side.Y) / 2.0 + 0.5, p.Dir * 4));
                break;
            case PieceKind.Pipe:
                result.Entities.Add(single(parts.Pipe, p.At, 0));
                break;
            case PieceKind.PipeDown:
                result.Entities.Add(single(parts.PipeToGround, p.At, p.Dir));
                break;
        }
    }
}

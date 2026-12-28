using System.Diagnostics;
using System.Text.Json.Nodes;
using Fdash.Core;

namespace Fdash.Analysis.Blueprints.Layout;

/// <summary>Auftrag fuer den <see cref="ChainLayouter"/>.</summary>
internal sealed class ChainRequest {
    /// <summary>Mengen und Maschinen einer Linie.</summary>
    public required ChainPlan Line { get; init; }
    public required int Lines { get; init; }
    /// <summary>
    /// Was der Block mit der Aussenwelt tauscht. Es gibt kein Hauptrezept, <see cref="LayoutWare.PerMachine"/> ist hier
    /// die Menge aller Linien zusammen.
    /// </summary>
    public required List<LayoutWare> Wares { get; init; }
    /// <summary>Die Maschine je Schritt, in der Reihenfolge von <see cref="ChainPlan.Steps"/>.</summary>
    public required IReadOnlyList<PlantMachine> Machines { get; init; }
    /// <summary>Anlagen, die Fluids vor Ort herstellen.</summary>
    public IReadOnlyList<PlantOrder> Plants { get; init; } = new List<PlantOrder>();
    public required LayoutParts Parts { get; init; }
}

/// <summary>
/// Setzt eine ganze Rezeptkette in einen Block.
///
/// Eine Linie ist ein Ringband: Es faehrt zwischen zwei Reihen Maschinen nach Westen und unter der unteren Reihe
/// zurueck. Jede Maschine nimmt sich ihre Zutat herunter und legt ihre Produkte wieder drauf; was die Kette fertig
/// verlaesst, holen Splitter mit Filter am rechten Ende heraus. Der Rest faehrt noch eine Runde, damit sind auch
/// Ruecklaeufe kein Sonderfall.
///
/// Verstopfen kann der Ring nur, wenn er voll laeuft. Deshalb kommt der Rohstoff durch ein Tor, das schliesst, sobald
/// genug auf dem Ring liegt. Alles andere darauf ist aus dem Rohstoff entstanden, also begrenzt das eine Tor alles.
/// Dazu laesst ein Taktgeber den Rohstoff in kleinen Stuecken auf: Am Stueck kaeme er als dichter Pulk, neben dem keine
/// Maschine etwas ablegen kann, und danach fehlte er bis zur naechsten Runde.
/// </summary>
internal sealed class ChainLayouter {
    // Rechts der Stationen bleibt eine Gasse fuer ihre Belts und Rohre frei.
    private const int cell = 128, besideStations = 114;
    private const int margin = 9, rightZone = 89, perTile = 8, redWire = 1, redOutput = 3;
    // So voll darf der Ring werden: Darueber finden die Inserter keine Luecke mehr, darunter fehlt Nachschub.
    private const double full = 0.75;
    // So viel davon hoechstens Rohstoff, damit den Zwischenstufen Platz bleibt.
    private const double fullOfRaw = 0.35;
    // Laenge eines Takts in Ticks, und wie viel mehr Rohstoff er durchlaesst, als die Maschinen brauchen.
    private const int beat = 120;
    private const double spare = 1.04;
    // Vom Belt greift ein Inserter etwas langsamer als aus einer Kiste.
    private const double hand = 0.85;

    private readonly ChainRequest request;
    private readonly LayoutParts parts;
    private readonly Func<IReadOnlyList<Stop>, Ground> prepare;
    private readonly TimeSpan limit;
    private readonly CancellationToken cancel;
    private readonly Stopwatch clock = Stopwatch.StartNew();

    public string? Failure { get; private set; }
    /// <summary>Woran die Varianten gescheitert sind.</summary>
    public Dictionary<string, int> Attempts { get; } = new Dictionary<string, int>();

    public ChainLayouter(ChainRequest request, Func<IReadOnlyList<Stop>, Ground> prepare, TimeSpan limit, CancellationToken cancel) {
        this.request = request;
        this.prepare = prepare;
        this.limit = limit;
        this.cancel = cancel;
        parts = request.Parts;
    }

    /// <summary>Was ein Ring an Rohstoff aufnehmen kann: Er faehrt am Anfang neben dem mit, was gerade im Kreis laeuft.</summary>
    public static double MostPerLine(LayoutParts parts) => parts.BeltPerSecond * 0.45;

    /// <summary>Eine Maschine am Ring; X und Y sind ihre linke obere Ecke.</summary>
    private sealed record Seat(int Step, MachineView View, bool Above, int X, int Y);

    /// <summary>Eine Linie mit ihren Hoehen: Hinweg, Rueckweg und oberste Zeile der Maschinen.</summary>
    private sealed record Loop(int Index, List<Seat> Seats, int Left, int Right, int Out, int Back, int Top);

    private sealed class Site {
        private int lastId;

        public required Router Router { get; init; }
        public required LayoutResult Result { get; init; }
        public required Ground Ground { get; init; }
        public required double LaneLimit { get; init; }
        public List<Net> Nets { get; } = new List<Net>();
        public HashSet<Tile> KeepFree { get; } = new HashSet<Tile>();
        public HashSet<Tile> GoodPole { get; } = new HashSet<Tile>();
        public List<(Tile From, Tile To)> Consumers { get; } = new List<(Tile, Tile)>();
        public List<List<Tile>> Poles { get; } = new List<List<Tile>>();
        /// <summary>Das Innere der Ringe: Dort stehen nur ihre Maschinen und Masten.</summary>
        public HashSet<Tile> Closed { get; } = new HashSet<Tile>();
        /// <summary>Wo keine weitere Anlage stehen darf.</summary>
        public HashSet<Tile> Reserved => KeepFree.Concat(Closed).ToHashSet();

        public Net Net(string name, NetKind kind) {
            Net? net = Nets.FirstOrDefault(n => n.Name == name);
            if(net != null) return net;
            net = new Net { Id = ++lastId, Name = name, Kind = kind, LaneLimit = LaneLimit };
            Nets.Add(net);
            return net;
        }

        public Tile Terminal(LayoutWare ware) => Ground.Terminals.First(t => t.Stop.Ware == ware).At;
    }

    public LayoutResult? Solve() {
        List<int> order = sequence();
        bool wet = request.Machines.Any(m => m.Views[0].Ports.Any(p => p.Fluid != null));
        List<Stop> stops = request.Wares.Where(w => w.Station).OrderBy(w => w.Output ? 0 : w.Fluid ? 1 : 2).Select(w => new Stop(w, 0)).ToList();
        Ground ground = prepare(stops);
        foreach((int right, int left, int bottom) in fields(ground)) {
            foreach(int head in wet ? new[] { 6, 8, 10, 4 } : new[] { 1, 2 }) {
                if(clock.Elapsed > limit || cancel.IsCancellationRequested) {
                    Failure = "timeout";
                    return null;
                }
                LayoutResult? result = build(order, stops, ground, right, left, bottom, head);
                if(result != null) return result;
            }
        }
        Failure = Attempts.OrderByDescending(a => a.Value).Select(a => a.Key).FirstOrDefault(k => !k.StartsWith("stuck", StringComparison.Ordinal)) ?? "no_space";
        return null;
    }

    /// <summary>
    /// Wo die Linien liegen duerfen: Spalte, in der die Ringe wieder nach oben fahren, erste erlaubte Spalte und unterste
    /// Zeile. Am kuerzesten sind die Wege ueber den Stationen; in einem breiten Block geht es auch bis zum rechten Rand
    /// oder ganz in der rechten Zelle, dort dafuer ueber die volle Hoehe.
    /// </summary>
    private static IEnumerable<(int Right, int Left, int Bottom)> fields(Ground ground) {
        int width = ground.Taken.GetLength(0), height = ground.Taken.GetLength(1), above = ground.TopLimit - 2;
        yield return (98, margin, above);
        if(width > cell) {
            foreach(int right in new[] { width - 30, width - 36 }) {
                yield return (right, margin, above);
                yield return (right, besideStations, height - margin - 4);
            }
        }
        foreach(int right in new[] { 95, 92, 101 }) yield return (right, margin, above);
    }

    private bool fail(string what) {
        Attempts[what] = Attempts.GetValueOrDefault(what) + 1;
        return false;
    }

    // --------------------------------------------------------------- Reihenfolge

    private static bool solidIn(ChainStep s, string ware) => s.Recipe.Ingredients.Any(i => i.Name == ware && i.Type != "fluid");

    /// <summary>Steht am Ring; reine Fluidmaschinen haben dort nichts verloren.</summary>
    private static bool atRing(ChainStep s) => s.Recipe.Ingredients.Concat(s.Recipe.Products).Any(i => i.Type != "fluid");

    /// <summary>
    /// Die Schritte in der Reihenfolge, in der ihre Maschinen am Ring stehen. Immer kommt der spaeteste, fuer den schon
    /// genug vorbeifaehrt: So wird jede Zwischenware gleich wieder heruntergenommen und der Belt nirgends unnoetig voll.
    /// </summary>
    private List<int> sequence() {
        ChainPlan line = request.Line;
        Dictionary<string, double> flow = new Dictionary<string, double>(StringComparer.Ordinal) { [line.Raw] = line.RawPerSecond };
        int[] open = line.Steps.Select(s => atRing(s) ? s.Machines : 0).ToArray();
        // Fluids fliessen, ohne auf den Belt zu warten; wer nur sie braucht, stellt sich hinter seinen Lieferanten.
        List<int> order = new List<int>();
        double ready(int i) {
            ChainStep s = line.Steps[i];
            double need = s.CraftsPerSecond / s.Machines * s.Recipe.Ingredients.Where(x => x.Name == s.Ware).Sum(x => x.Amount);
            return flow.GetValueOrDefault(s.Ware) / need;
        }
        while(open.Any(n => n > 0)) {
            List<int> left = Enumerable.Range(0, open.Length).Where(i => open[i] > 0).ToList();
            int next = left.Where(i => ready(i) >= 0.98).DefaultIfEmpty(-1).Max();
            if(next < 0) next = left.OrderByDescending(ready).ThenBy(i => i).First();
            open[next]--;
            order.Add(next);
            run(next, line.Steps[next].CraftsPerSecond / line.Steps[next].Machines);
        }
        return order;

        void run(int i, double crafts) {
            ChainStep s = line.Steps[i];
            flow[s.Ware] = Math.Max(0, flow.GetValueOrDefault(s.Ware) - crafts * s.Recipe.Ingredients.Where(x => x.Name == s.Ware).Sum(x => x.Amount));
            foreach(RecipeIo p in s.Recipe.Products) flow[p.Name] = flow.GetValueOrDefault(p.Name) + crafts * s.Yield(p);
            // Eine reine Fluidmaschine steht abseits, ihr Ergebnis ist hier aber schon zu haben.
            for(int k = 0; k < line.Steps.Count; k++) {
                ChainStep f = line.Steps[k];
                if(atRing(f) || flow.GetValueOrDefault(f.Ware) <= 1e-9) continue;
                double amount = f.Recipe.Ingredients.Where(x => x.Name == f.Ware).Sum(x => x.Amount);
                run(k, flow[f.Ware] / amount);
            }
        }
    }

    // --------------------------------------------------------------- Aufbau

    /// <param name="right">Spalte, in der der Ring wieder nach oben faehrt.</param>
    /// <param name="first">Weiter links darf keine Linie anfangen.</param>
    /// <param name="bottom">Rueckweg der untersten Linie.</param>
    /// <param name="head">Freie Zeilen ueber jeder Linie, vor allem fuer Rohre.</param>
    private LayoutResult? build(List<int> order, List<Stop> stops, Ground ground, int right, int first, int bottom, int head) {
        int width = ground.Taken.GetLength(0), height = ground.Taken.GetLength(1);
        Router router = new Router(parts.BeltReach, parts.PipeReach, width, height);
        for(int x = 0; x < width; x++) {
            for(int y = 0; y < height; y++) {
                bool field = x >= margin && x < width - margin && y >= margin && y < height - margin && (y <= ground.TopLimit || x >= rightZone);
                if(!field || ground.Taken[x, y]) router.Block(new Tile(x, y));
            }
        }
        Site site = new Site {
            Router = router, Ground = ground, LaneLimit = parts.BeltPerSecond / 2 * 0.97,
            Result = new LayoutResult {
                Rows = 2 * request.Lines, Rings = request.Lines, Machines = request.Line.Machines * request.Lines, Stops = stops,
                Variant = $"chain {request.Lines}x{request.Line.Machines} right{right} left{first} head{head}"
            }
        };
        foreach(LayoutWare w in request.Wares.Where(w => w.Fluid && w.Station)) {
            Net net = site.Net(pipeKey(w.Name, 0), NetKind.Pipe);
            Tile at = site.Terminal(w);
            net.Ports.Add(new List<Crossing> { new Crossing(at, Dir.East) });
            router.OwnEdge(at, Dir.East, net.Id);
        }

        for(int i = request.Lines - 1; i >= 0; i--) {
            Loop? loop = seat(order, i, right, first, bottom);
            if(loop == null || loop.Top - (i == 0 ? Math.Min(head, 2) : head) < margin) {
                fail("no_space");
                return null;
            }
            if(!place(loop, site)) return null;
            bottom = loop.Top - head - 1;
        }
        if(!placePlants(site, right)) {
            fail("no_plant_space");
            return null;
        }
        if(!connect(site, right)) return null;

        List<Tile>? poles = LayoutTools.PlacePoles(parts, router, site.Consumers, site.KeepFree, site.GoodPole);
        if(poles == null) {
            fail("no_power");
            return null;
        }
        foreach(Tile t in poles) {
            router.Block(t);
            site.Poles.Add(new List<Tile> { t });
        }
        foreach(Tile t in site.Closed) router.Block(t);
        List<Tile> relays = new List<Tile>();
        List<Tile> grid = ground.Poles.Select(p => new Tile((int)Math.Floor(p.X), (int)Math.Floor(p.Y))).ToList();
        bool free(Tile t) => router.IsFree(t) && !site.KeepFree.Contains(t);
        bool aside(Tile t) => free(t) && (t.X <= right || t.X > width - margin - 3);
        if(!LayoutTools.Join(parts, grid, site.Poles, router, aside, relays) && !LayoutTools.Join(parts, grid.Concat(relays).ToList(), site.Poles, router, free, relays)) {
            fail("no_power");
            return null;
        }
        foreach(Tile t in poles.Concat(relays)) site.Result.Entities.Add(LayoutTools.Single(parts.Pole, t, 0));

        site.Nets.RemoveAll(n => n.Empty);
        if(!router.Route(site.Nets, 60, () => clock.Elapsed > limit || cancel.IsCancellationRequested)) {
            fail("no_route");
            fail("stuck " + router.Stuck);
            return null;
        }
        foreach(Net net in site.Nets) foreach(Piece p in net.Pieces) site.Result.Entities.Add(LayoutTools.Entity(parts, p));
        site.Result.Lamps.AddRange(LayoutTools.Lamps(parts, poles.Concat(relays), router.IsFree));
        return site.Result;
    }

    // Zwischenfluids bleiben in ihrer Linie, alles andere teilen sich die Linien: auch was zwar im Block entsteht, aber
    // zusaetzlich von aussen kommt, sonst haette nur die erste Linie etwas davon.
    private string pipeKey(string fluid, int line) =>
        request.Line.Inner.Any(w => w.Name == fluid) && request.Wares.All(w => w.Name != fluid) ? $"pipe:{fluid}#{line}" : $"pipe:{fluid}";

    /// <summary>
    /// Verteilt die Maschinen auf beide Seiten des Belts, von rechts nach links. Inserter legen immer auf die ferne Spur,
    /// durch den Wechsel fuellen sich also beide. Wer Rohre braucht, steht oben, dort ist Platz dafuer.
    /// </summary>
    private Loop? seat(List<int> order, int index, int right, int first, int back) {
        List<(int Step, MachineView View, bool Above, int X)> seats = new List<(int, MachineView, bool, int)>();
        int[] edge = { right - 2, right - 2 };
        bool[] pipesLeft = { false, false };
        foreach(int step in order) {
            PlantMachine machine = request.Machines[step];
            bool wet = machine.Views[0].Ports.Any(p => p.Fluid != null);
            MachineView? view = wet ? viewFor(machine) : machine.Views[0];
            if(view == null) return null;
            int side = wet || edge[0] > edge[1] ? 0 : 1;
            // Zwischen zwei Rohranschluessen braucht jeder seine Spalte und dazwischen eine Luecke.
            bool pipeRight = wet && sidePort(view, Dir.East);
            int gap = pipeRight && pipesLeft[side] ? 3 : pipeRight || pipesLeft[side] ? 2 : 0;
            int x = edge[side] - gap - view.Width + 1;
            seats.Add((step, view, side == 0, x));
            edge[side] = x - 1;
            pipesLeft[side] = wet && sidePort(view, Dir.West);
        }
        int depth = seats.Where(s => !s.Above).Select(s => s.View.Height).DefaultIfEmpty(7).Max();
        int over = seats.Where(s => s.Above).Select(s => s.View.Height).DefaultIfEmpty(0).Max();
        // So viele Splitter muessen rechts zwischen Rueck- und Hinweg uebereinander passen.
        depth = Math.Max(depth, 2 * extracted().Count - 2);
        int spine = back - depth - 2, left = edge.Min() - (pipesLeft.Any(p => p) ? 2 : 0);
        if(left < first) return null;
        return new Loop(index, seats.Select(s => new Seat(s.Step, s.View, s.Above, s.X, s.Above ? spine - 1 - s.View.Height : spine + 2)).ToList(),
            left, right, spine, back, spine - 1 - over);
    }

    private static bool sidePort(MachineView view, int dir) => view.Ports.Where(p => p.Fluid != null).GroupBy(p => p.Group)
        .Any(g => g.All(p => p.Dir != Dir.North) && g.Any(p => p.Dir == dir));

    /// <summary>Die Lage, in der die Rohre am ehesten nach oben weggehen; unten faehrt der Belt.</summary>
    private static MachineView? viewFor(PlantMachine machine) => machine.Views
        .Select(v => (View: v, Groups: v.Ports.Where(p => p.Fluid != null).GroupBy(p => p.Group).ToList()))
        .Where(v => v.Groups.All(g => g.Any(p => p.Dir != Dir.South)))
        .OrderBy(v => v.Groups.Count(g => g.All(p => p.Dir != Dir.North))).Select(v => v.View).FirstOrDefault();

    /// <summary>Was die Kette als Item verlaesst, das Ziel zuerst.</summary>
    private List<ChainWare> extracted() => request.Line.Outputs.Where(o => o.Type != "fluid").ToList();

    private (InserterKind Kind, int Count) hands(double perSecond) {
        int count(InserterKind k) => Math.Max(1, (int)Math.Ceiling(perSecond / (k.PerSecond * hand) - 1e-6));
        return parts.FastInserter != null && count(parts.Inserter) > 1 ? (parts.FastInserter, count(parts.FastInserter)) : (parts.Inserter, count(parts.Inserter));
    }

    private bool place(Loop loop, Site site) {
        Router router = site.Router;
        List<LayoutEntity> entities = site.Result.Entities;
        List<Tile> area = loop.Seats.SelectMany(s => rectangle(s.X, s.Y, s.View.Width, s.View.Height)).ToList();
        if(area.Any(router.IsBlocked)) return fail("no_space");
        foreach(Tile t in area) router.Block(t);

        foreach(Seat s in loop.Seats) if(!placeMachine(s, loop, site)) return false;

        // Der Ring: auf dem Hinweg nach Westen, links herunter, unten zurueck und rechts durch die Splitter wieder hinauf.
        List<ChainWare> extra = request.Line.Inputs.Skip(1).Where(i => i.Type != "fluid").ToList();
        Dictionary<int, ChainWare> gates = extra.Select((w, i) => (w, X: loop.Right - 3 - 6 * i)).ToDictionary(g => g.X, g => g.w);
        List<(Tile At, int Dir)> ring = new List<(Tile, int)>();
        for(int x = loop.Right - 2; x > loop.Left; x--) ring.Add((new Tile(x, loop.Out), Dir.West));
        for(int y = loop.Out; y < loop.Back; y++) ring.Add((new Tile(loop.Left, y), Dir.South));
        for(int x = loop.Left; x < loop.Right; x++) if(!gates.ContainsKey(x)) ring.Add((new Tile(x, loop.Back), Dir.East));
        int capacity = ring.Count * perTile;
        List<ChainWare> wares = extracted();
        int exits = wares.Count;
        for(int y = loop.Back; y > loop.Out; y--) {
            int n = loop.Back - y;
            // Ungerade Zeilen von unten sind Splitter, solange noch etwas herauszuholen ist.
            if(n % 2 == 1 && n / 2 < exits) continue;
            ring.Add((new Tile(loop.Right, y), Dir.North));
        }
        ring.Add((new Tile(loop.Right, loop.Out), Dir.West));
        if(ring.Any(r => router.IsBlocked(r.At))) return fail("no_space");

        int reader = entities.Count;
        for(int i = 0; i < ring.Count; i++) {
            router.Block(ring[i].At);
            entities.Add(LayoutTools.Single(parts.Belt, ring[i].At, ring[i].Dir, i == 0 ? counting() : null));
        }
        for(int i = 0; i < wares.Count; i++) {
            Tile at = new Tile(loop.Right, loop.Back - 1 - 2 * i), exit = new Tile(loop.Right + 1, at.Y - 1);
            if(!claim(router, at, at.Step(Dir.East), exit)) return fail("no_space");
            entities.Add(new LayoutEntity(parts.Splitter, at.X + 1, at.Y + 0.5, Dir.North * 4, new JsonObject {
                ["filter"] = new JsonObject { ["name"] = wares[i].Name, ["quality"] = "normal", ["comparator"] = "=" }, ["output_priority"] = "right"
            }));
            entities.Add(LayoutTools.Single(parts.Belt, exit, Dir.East));
            site.Net(exitKey(wares[i].Name), NetKind.BeltMerge).Sources.Add(new Crossing(exit.Step(Dir.East), Dir.East));
            site.Net(exitKey(wares[i].Name), NetKind.BeltMerge).Loads.Add((wares[i].PerSecond / 2, wares[i].PerSecond / 2));
            site.KeepFree.Add(exit.Step(Dir.East));
        }

        // Das Tor fuer den Rohstoff: drei Belts hintereinander, jeder mit einer Bedingung, alle muessen offen sein.
        Tile merge = new Tile(loop.Right - 1, loop.Out - 1);
        Tile timed = merge.Step(Dir.East), first = timed.Step(Dir.East), second = first.Step(Dir.East);
        Tile counter = timed.Step(Dir.North, 2), pulse = counter.Step(Dir.East, 2);
        if(!claim(router, merge, merge.Step(Dir.South), timed, first, second, counter, counter.Step(Dir.East), pulse, pulse.Step(Dir.East))) return fail("no_space");
        entities.Add(new LayoutEntity(parts.Splitter, merge.X + 0.5, merge.Y + 1, Dir.West * 4, new JsonObject { ["input_priority"] = "left" }));
        int gated = entities.Count;
        entities.Add(LayoutTools.Single(parts.Belt, timed, Dir.West, gate("signal-C", "virtual", openFor(request.Line.RawPerSecond * spare))));
        entities.Add(LayoutTools.Single(parts.Belt, first, Dir.West, gate(request.Line.Raw, null, (int)(capacity * fullOfRaw))));
        entities.Add(LayoutTools.Single(parts.Belt, second, Dir.West, gate("signal-T", "virtual", (int)(capacity * full))));
        entities.Add(new LayoutEntity("arithmetic-combinator", counter.X + 1, counter.Y + 0.5, Dir.East * 4, new JsonObject {
            ["control_behavior"] = new JsonObject { ["arithmetic_conditions"] = new JsonObject {
                ["first_signal"] = signal("signal-each", "virtual"), ["second_constant"] = 1, ["operation"] = "*", ["output_signal"] = signal("signal-T", "virtual")
            } }
        }));
        entities.Add(new LayoutEntity("decider-combinator", pulse.X + 1, pulse.Y + 0.5, Dir.East * 4, ticking()));
        site.Result.Wires.Add(new LayoutWire(reader, redWire, gated + 1, redWire));
        site.Result.Wires.Add(new LayoutWire(reader, redWire, gated + 3, redWire));
        site.Result.Wires.Add(new LayoutWire(gated + 3, redOutput, gated + 2, redWire));
        site.Result.Wires.Add(new LayoutWire(gated + 4, redOutput, gated + 4, redWire));
        site.Result.Wires.Add(new LayoutWire(gated + 4, redOutput, gated, redWire));
        site.Consumers.Add((counter, counter.Step(Dir.East)));
        site.Consumers.Add((pulse, pulse.Step(Dir.East)));
        site.Net(feedKey(request.Line.Raw), NetKind.BeltFan).Goals.Add(BeltGoal.Into(second, Dir.West));
        site.KeepFree.Add(second.Step(Dir.East));

        if(gates.Count > 0 && !placeExtras(loop, gates, capacity, site)) return fail("no_space");

        // Zwischen Maschinen und Belt ist nur Platz fuer Masten.
        for(int x = loop.Left; x < loop.Right; x++) {
            for(int y = loop.Out - 1; y < loop.Back; y++) {
                Tile t = new Tile(x, y);
                site.Closed.Add(t);
                if(y == loop.Out - 1 || y == loop.Out + 1) site.GoodPole.Add(t);
            }
        }
        return true;
    }

    /// <summary>
    /// Jede weitere Zutat von aussen faehrt unten auf dem Rueckweg auf und hat ihre eigene Grenze, sonst wuerde sie sich
    /// ansammeln. Ein Belt meldet nur bis zum naechsten Splitter; deshalb meldet jedes Stueck fuer sich, im selben Netz
    /// ergibt das die Summe.
    /// </summary>
    private bool placeExtras(Loop loop, Dictionary<int, ChainWare> gates, int capacity, Site site) {
        List<LayoutEntity> entities = site.Result.Entities;
        double lap = capacity / (double)perTile / (parts.BeltPerSecond / perTile);
        Tile pulse = new Tile(loop.Right - 1, loop.Back + 1);
        if(!claim(site.Router, pulse, pulse.Step(Dir.East))) return false;
        int clocked = entities.Count, last = reading(new Tile(loop.Right - 1, loop.Back));
        entities.Add(new LayoutEntity("decider-combinator", pulse.X + 1, pulse.Y + 0.5, Dir.East * 4, ticking()));
        site.Result.Wires.Add(new LayoutWire(clocked, redOutput, clocked, redWire));
        site.Consumers.Add((pulse, pulse.Step(Dir.East)));
        (int Entity, int Port) beatFrom = (clocked, redOutput);
        foreach((int x, ChainWare w) in gates.OrderByDescending(g => g.Key)) {
            Tile split = new Tile(x, loop.Back), beside = split.Step(Dir.South), timed = beside.Step(Dir.West), door = timed.Step(Dir.West);
            if(!claim(site.Router, split, beside, timed, door, beside.Step(Dir.East))) return false;
            entities.Add(new LayoutEntity(parts.Splitter, split.X + 0.5, split.Y + 1, Dir.East * 4, new JsonObject { ["input_priority"] = "left" }));
            // Zum Anfahren muessen sich erst die Maschinen fuellen, deshalb darf doppelt so viel kommen, wie sie verbrauchen.
            entities.Add(LayoutTools.Single(parts.Belt, timed, Dir.East, gate("signal-C", "virtual", openFor(w.PerSecond * 2))));
            entities.Add(LayoutTools.Single(parts.Belt, door, Dir.East, gate(w.Name, null, Math.Max(16, (int)Math.Ceiling(w.PerSecond * lap * 2)))));
            site.Result.Wires.Add(new LayoutWire(beatFrom.Entity, beatFrom.Port, entities.Count - 2, redWire));
            beatFrom = (entities.Count - 2, redWire);
            int before = reading(split.Step(Dir.West));
            site.Result.Wires.Add(new LayoutWire(last, redWire, before, redWire));
            site.Result.Wires.Add(new LayoutWire(before, redWire, entities.Count - 1, redWire));
            last = before;
            site.Net(feedKey(w.Name), NetKind.BeltFan).Goals.Add(BeltGoal.Into(door, Dir.East));
            site.KeepFree.Add(door.Step(Dir.South));
        }
        return true;

        int reading(Tile t) {
            int at = entities.FindIndex(e => e.Name == parts.Belt && e.X == t.X + 0.5 && e.Y == t.Y + 0.5);
            entities[at] = entities[at] with { Extra = counting() };
            return at;
        }
    }

    /// <summary>So viele Ticks je Takt muss ein Belt fahren, damit diese Menge durchkommt.</summary>
    private int openFor(double perSecond) => (int)Math.Ceiling(beat * Math.Min(1, perSecond / parts.BeltPerSecond));

    private static string exitKey(string ware) => "exit:" + ware;

    private static string feedKey(string ware) => "feed:" + ware;

    private static bool claim(Router router, params Tile[] tiles) {
        if(tiles.Any(router.IsBlocked)) return false;
        foreach(Tile t in tiles) router.Block(t);
        return true;
    }

    private static IEnumerable<Tile> rectangle(int x, int y, int width, int height) =>
        Enumerable.Range(0, width).SelectMany(dx => Enumerable.Range(0, height).Select(dy => new Tile(x + dx, y + dy)));

    /// <summary>Meldet, was auf dem ganzen Belt bis zum naechsten Splitter liegt.</summary>
    private static JsonObject counting() => new JsonObject {
        ["control_behavior"] = new JsonObject { ["circuit_read_hand_contents"] = true, ["circuit_contents_read_mode"] = 2 }
    };

    /// <summary>Ein Belt, der nur faehrt, solange weniger als <paramref name="most"/> gemeldet wird.</summary>
    private static JsonObject gate(string name, string? type, int most) {
        return new JsonObject { ["control_behavior"] = new JsonObject {
            ["circuit_enabled"] = true,
            ["circuit_condition"] = new JsonObject { ["first_signal"] = signal(name, type), ["constant"] = most, ["comparator"] = "<" }
        } };
    }

    private static JsonObject signal(string name, string? type) {
        JsonObject made = new JsonObject { ["name"] = name };
        if(type != null) made["type"] = type;
        return made;
    }

    /// <summary>Zaehlt signal-C jeden Tick um eins hoch und faengt nach einem Takt wieder bei null an.</summary>
    private static JsonObject ticking() => new JsonObject {
        ["control_behavior"] = new JsonObject { ["decider_conditions"] = new JsonObject {
            ["conditions"] = new JsonArray(new JsonObject { ["first_signal"] = signal("signal-C", "virtual"), ["constant"] = beat - 1, ["comparator"] = "<" }),
            ["outputs"] = new JsonArray(new JsonObject { ["signal"] = signal("signal-C", "virtual") },
                new JsonObject { ["signal"] = signal("signal-C", "virtual"), ["copy_count_from_input"] = false })
        } }
    };

    private bool placeMachine(Seat seat, Loop loop, Site site) {
        ChainStep step = request.Line.Steps[seat.Step];
        place(request.Machines[seat.Step], seat.View, new Tile(seat.X, seat.Y), loop.Index, site);
        // Vom Belt aus gesehen: wohin es zur Maschine geht, und in welcher Zeile die Inserter stehen.
        int inward = seat.Above ? Dir.North : Dir.South, row = loop.Out + (seat.Above ? -1 : 1);
        List<RecipeIo> solids = step.Recipe.Ingredients.Where(i => i.Type != "fluid").ToList();
        List<(string Name, int Dir, JsonObject? Extra)> inputs = new List<(string, int, JsonObject?)>(), outputs = new List<(string, int, JsonObject?)>();
        foreach(RecipeIo i in solids) {
            (InserterKind kind, int count) = hands(i.Amount * step.Each);
            for(int n = 0; n < count; n++) inputs.Add((kind.Name, inward, solids.Count == 1 ? null : filter(i.Name)));
        }
        double made = step.Recipe.Products.Where(p => p.Type != "fluid").Sum(step.Yield) * step.Each;
        if(made > 0) {
            (InserterKind kind, int count) = hands(made);
            for(int n = 0; n < count; n++) outputs.Add((kind.Name, Dir.Opposite(inward), null));
        }
        // Ein Platz bleibt frei fuer den Mast.
        if(inputs.Count + outputs.Count >= seat.View.Width) return fail("inserter_limit");
        // Der Belt kommt von rechts: erst greifen, dann ablegen, so ist dort gerade eine Luecke.
        IEnumerable<(int Offset, (string Name, int Dir, JsonObject? Extra) Hand)> all = inputs.Select((h, i) => (seat.View.Width - 1 - i, h)).Concat(outputs.Select((h, i) => (i, h)));
        foreach((int offset, (string name, int dir, JsonObject? extra)) in all) {
            Tile t = new Tile(seat.X + offset, row);
            if(!claim(site.Router, t)) return fail("no_space");
            // Im Blueprint zeigt ein Inserter dorthin, wo er greift.
            site.Result.Entities.Add(LayoutTools.Single(name, t, Dir.Opposite(dir), extra));
            site.Consumers.Add((t, t));
        }
        return true;
    }

    private static JsonObject filter(string ware) => new JsonObject {
        ["use_filters"] = true,
        ["filters"] = new JsonArray(new JsonObject { ["index"] = 1, ["name"] = ware, ["quality"] = "normal", ["comparator"] = "=" })
    };

    /// <summary>Eine Maschine samt ihren Rohranschluessen; der Platz ist schon gesperrt.</summary>
    private void place(PlantMachine machine, MachineView view, Tile corner, int line, Site site) {
        JsonObject extra = machine.Extra?.DeepClone().AsObject() ?? new JsonObject();
        if(machine.Recipe != null) extra["recipe"] = machine.Recipe;
        if(view.Mirror) extra["mirror"] = true;
        site.Result.Entities.Add(new LayoutEntity(machine.Building, corner.X + view.Width / 2.0, corner.Y + view.Height / 2.0, view.Direction * 4, extra));
        site.Consumers.Add((corner, new Tile(corner.X + view.Width - 1, corner.Y + view.Height - 1)));
        foreach(IGrouping<(int Group, string? Fluid), MachinePort> g in view.Ports.GroupBy(p => (p.Group, p.Fluid))) {
            List<Crossing> at = g.Select(p => new Crossing(new Tile(corner.X + p.X, corner.Y + p.Y), p.Dir)).ToList();
            if(g.Key.Fluid == null) {
                foreach(Crossing c in at) site.Router.ForbidEdge(c.At, c.Dir);
                continue;
            }
            attach(g.Key.Fluid, line, at, site);
        }
    }

    private void attach(string fluid, int line, List<Crossing> at, Site site) {
        Net net = site.Net(pipeKey(fluid, line), NetKind.Pipe);
        foreach(Crossing c in at) site.Router.OwnEdge(c.At, c.Dir, net.Id);
        List<Crossing> open = at.Where(c => !site.Router.IsBlocked(c.At)).ToList();
        net.Ports.Add(open.Count > 0 ? open : at);
        Crossing best = open.Concat(at).OrderBy(c => c.Dir == Dir.South).First();
        for(int i = 0; i < 2; i++) site.KeepFree.Add(best.At.Step(best.Dir, i));
    }

    // --------------------------------------------------------------- Anlagen abseits des Rings

    /// <summary>Reine Fluidmaschinen der Kette und Pumpen, jede moeglichst nah an dem, womit sie verbunden ist.</summary>
    private bool placePlants(Site site, int right) {
        List<(PlantOrder Order, int Line)> orders = new List<(PlantOrder, int)>();
        for(int i = 0; i < request.Line.Steps.Count; i++) {
            ChainStep s = request.Line.Steps[i];
            if(atRing(s)) continue;
            List<Plant> shapes = PlantSketch.Alone(parts, request.Machines[i]);
            if(shapes.Count == 0) return false;
            for(int line = 0; line < request.Lines; line++) orders.Add((new PlantOrder(s.Ware, shapes, s.Machines), line));
        }
        orders.AddRange(request.Plants.Select(p => (p, 0)));
        foreach((PlantOrder order, int line) in orders) {
            for(int n = 0; n < order.Count; n++) {
                Dictionary<string, int[,]?> near = order.Shapes[0].Pipes.Select(p => p.Fluid).Distinct()
                    .ToDictionary(f => f, f => LayoutTools.Distances(site.Router, site.Net(pipeKey(f, line), NetKind.Pipe).Ports.Select(p => p[0].At)));
                (Plant Plant, Tile At)? spot = LayoutTools.FindSpot(site.Router, order.Shapes, site.Reserved, (plant, at) => {
                    if(at.Y + plant.Height > site.Ground.TopLimit && at.X <= rightZone + 11) return null;
                    double cost = at.X + plant.Width > right + 1 && at.X < right + 12 ? 25 : 0;
                    foreach(PlantPipe p in plant.Pipes) if(near[p.Fluid] is int[,] d) cost += d[at.X + p.At[0].At.X, at.Y + p.At[0].At.Y];
                    return cost;
                });
                if(spot == null) return false;
                (Plant plant, Tile corner) = spot.Value;
                Tile move(Tile t) => new Tile(t.X + corner.X, t.Y + corner.Y);
                foreach(Tile t in plant.Tiles) site.Router.Block(move(t));
                foreach(LayoutEntity e in plant.Entities) site.Result.Entities.Add(e with { X = e.X + corner.X, Y = e.Y + corner.Y, Machine = null });
                site.Poles.Add(plant.Poles.Select(move).ToList());
                foreach(PlantPipe p in plant.Pipes) attach(p.Fluid, line, p.At.Select(a => a with { At = move(a.At) }).ToList(), site);
                foreach(Crossing a in plant.Closed) site.Router.ForbidEdge(move(a.At), a.Dir);
            }
        }
        return true;
    }

    // --------------------------------------------------------------- Stationen und Abfluesse

    private bool connect(Site site, int right) {
        Router router = site.Router;
        foreach(LayoutWare w in request.Wares.Where(w => !w.Output && !w.Fluid)) {
            site.Net(feedKey(w.Name), NetKind.BeltFan).Sources.Add(new Crossing(site.Terminal(w), Dir.East));
        }
        // Ohne Station faehrt alles, was verbrannt wird, zusammen in einen Verbrenner.
        List<LayoutWare> burnt = new List<LayoutWare>();
        foreach(LayoutWare w in request.Wares.Where(w => w.Output && !w.Fluid)) {
            if(!w.Station) {
                burnt.Add(w);
                continue;
            }
            Tile inlet = site.Terminal(w);
            BeltGoal entrance = BeltGoal.Into(inlet, Dir.West);
            if(w.Drains.Count > 0) {
                // Der Splitter bedient zuerst die Station; erst wenn sie voll ist, geht der Rest nach Sueden weg.
                Tile split = inlet.Step(Dir.East, 3), spill = split.Step(Dir.South).Step(Dir.West);
                if(!claim(router, split, split.Step(Dir.South), inlet.Step(Dir.East), inlet.Step(Dir.East, 2))) return fail("no_space");
                site.Result.Entities.Add(LayoutTools.Single(parts.Belt, inlet.Step(Dir.East), Dir.West));
                site.Result.Entities.Add(LayoutTools.Single(parts.Belt, inlet.Step(Dir.East, 2), Dir.West));
                site.Result.Entities.Add(new LayoutEntity(parts.Splitter, split.X + 0.5, split.Y + 1, Dir.West * 4, new JsonObject { ["output_priority"] = "right" }));
                Net net = site.Net("spill:" + w.Name, NetKind.BeltFan);
                net.Sources.Add(new Crossing(spill, Dir.West));
                if(!drain(w.Drains, w.PerMachine, false, spill, net, right, site)) return fail("no_drain_space");
                // In einen Splitter kommt man nur von hinten.
                entrance = new BeltGoal(split, 1 << Dir.West);
            }
            site.Net(exitKey(w.Name), NetKind.BeltMerge).Goals.Add(entrance);
        }
        if(burnt.Count > 0) {
            Net waste = site.Net("waste", NetKind.BeltMerge);
            foreach(LayoutWare w in burnt) {
                Net own = site.Net(exitKey(w.Name), NetKind.BeltMerge);
                waste.Sources.AddRange(own.Sources);
                waste.Loads.AddRange(own.Loads);
                site.Nets.Remove(own);
            }
            Tile near = new Tile(waste.Sources.Max(s => s.At.X), (int)waste.Sources.Average(s => s.At.Y));
            if(!drain(burnt[0].Drains, burnt.Sum(w => w.PerMachine), false, near, waste, right, site)) return fail("no_drain_space");
        }
        foreach(LayoutWare w in request.Wares.Where(w => w.Output && w.Fluid && w.Drains.Count > 0)) {
            Net net = site.Net(pipeKey(w.Name, 0), NetKind.Pipe);
            int count = Math.Max(1, (int)Math.Ceiling(w.PerMachine / w.Drains[^1].PerSecond));
            for(int n = 0; n < count; n++) if(!drain(w.Drains, w.PerMachine / count, true, net.Ports[n % net.Ports.Count][0].At, net, right, site)) return fail("no_drain_space");
        }
        return true;
    }

    /// <summary>Stellt einen Verbrenner oder ein Schluckloch auf und macht seinen Anschluss zum Ziel des Netzes.</summary>
    private bool drain(IReadOnlyList<DrainModule> modules, double load, bool fluid, Tile near, Net net, int right, Site site) {
        foreach(DrainModule m in modules.Where(m => m.PerSecond >= load)) {
            if(LayoutTools.FindSpot(site.Router, m, near, site.Reserved, right + 1, right + 9) is not Tile at) continue;
            int first = site.Result.Entities.Count;
            foreach(LayoutWire e in m.Wires) site.Result.Wires.Add(new LayoutWire(first + e.A, e.PortA, first + e.B, e.PortB));
            foreach(Tile t in rectangle(at.X, at.Y, m.Width, m.Height)) site.Router.Block(t);
            foreach(LayoutEntity e in m.Entities) {
                site.Result.Entities.Add(e with { X = e.X + at.X, Y = e.Y + at.Y });
                if(e.Name == parts.Pole) site.Poles.Add(new List<Tile> { new Tile(at.X + (int)Math.Floor(e.X), at.Y + (int)Math.Floor(e.Y)) });
            }
            Tile port = new Tile(at.X + m.Port.X, at.Y + m.Port.Y);
            site.KeepFree.Add(port);
            if(fluid) {
                net.Ports.Add(new List<Crossing> { new Crossing(port, m.PortDir) });
                site.Router.OwnEdge(port, m.PortDir, net.Id);
            } else {
                net.Goals.Add(BeltGoal.Into(port, m.PortDir));
            }
            return true;
        }
        return false;
    }
}

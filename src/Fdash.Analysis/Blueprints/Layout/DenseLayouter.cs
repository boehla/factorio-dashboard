using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Fdash.Analysis.Blueprints.Layout;

/// <summary>
/// Stellt moeglichst viele Maschinen in einen Block aus einer oder mehreren Zellen.
///
/// Die Reihen stehen Ruecken an Ruecken (<see cref="RowPattern"/>) links und rechts einer senkrechten
/// Sammelstrasse, die neben den Stationen beginnt. Das zerlegt die Aufgabe: Die Gaenge zwischen den Reihen sind
/// voneinander unabhaengig und werden je Form einmal geloest (<see cref="AisleSolver"/>), danach verlegt der
/// <see cref="Router"/> nur noch die Sammelstrasse. Wie viele Maschinen ein Muster fasst, laesst sich vorher
/// ausrechnen; probiert wird also vom groessten zum kleinsten.
/// </summary>
internal sealed class DenseLayouter {
    private const int cell = 128, margin = 8, corner = StationBlockBuilder.FieldCorner;
    private const int rightOfStations = 100;
    private const int rightZone = 89, leftOfStations = 36;
    // Spalten je Ring neben den Stationen, und so viele Belts hinter einer Auffahrt zaehlen mit: bis zur naechsten Station.
    private const int ringPitch = 6, meter = 8, redWire = 1;
    // Auf demselben Rechner laeuft meist auch der Spielserver.
    private static readonly int parallel = Math.Clamp(Environment.ProcessorCount / 3, 1, 4);

    private readonly DenseRequest request;
    private readonly LayoutRequest main;
    private readonly LayoutParts parts;
    private readonly AisleSolver aisles;
    private readonly Func<IReadOnlyList<Stop>, Ground> prepare;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly TimeSpan limit;
    private readonly CancellationToken cancel;
    private readonly Dictionary<string, (List<Stop> Stops, Ground Ground)> grounds = new Dictionary<string, (List<Stop>, Ground)>();
    private readonly int width, height;
    /// <summary>So viele Maschinen sind schon untergebracht, kleinere Ergebnisse braucht niemand mehr.</summary>
    private volatile int floor;

    /// <summary>Wie bei <see cref="BlockLayouter.Failure"/>, dazu open_sides: Anschluesse liegen fuer dichte Reihen ungeeignet.</summary>
    public string? Failure { get; private set; }
    /// <summary>Woran die einzelnen Varianten gescheitert sind.</summary>
    public Dictionary<string, int> Attempts { get; } = new Dictionary<string, int>();
    /// <summary>So viele Maschinen passen rechnerisch hinein, wenn die Suche an der Zahl gescheitert ist.</summary>
    public int? Fits { get; private set; }

    public DenseLayouter(DenseRequest request, Func<IReadOnlyList<Stop>, Ground> prepare, TimeSpan limit, CancellationToken cancel) {
        this.request = request;
        this.prepare = prepare;
        this.limit = limit;
        this.cancel = cancel;
        main = request.Main;
        parts = main.Parts;
        aisles = new AisleSolver(parts);
        width = request.CellsWide * cell;
        height = request.CellsHigh * cell;
    }

    /// <summary>Mehrere Reihen eines Schritts uebereinander auf einer Seite der Sammelstrasse.</summary>
    private sealed class Band {
        public required RowPattern Pattern { get; init; }
        /// <summary>Richtung von der Sammelstrasse weg.</summary>
        public required int Along { get; init; }
        /// <summary>Spalte des ersten Tiles der ersten Maschine jeder Reihe.</summary>
        public required int Edge { get; init; }
        /// <summary>Seite des Musters, die im obersten Gang liegt.</summary>
        public required int First { get; init; }
        /// <summary>Maschinen je Reihe von oben nach unten.</summary>
        public required List<int> Rows { get; init; }
        public List<(Aisle Aisle, int Top)> Aisles { get; } = new List<(Aisle, int)>();
        public List<int> RowTops { get; } = new List<int>();
        public int Height { get; set; }
        public int Top { get; set; }

        public int SideOf(int aisle) => (First + aisle) % 2;
        public int Left(int row) => Along == Dir.West ? Edge - Pattern.Span(Rows[row]) + 1 : Edge;
    }

    /// <summary>Muster und Spaltenzahl links und rechts der Sammelstrasse.</summary>
    private sealed class Candidate {
        public required RowPattern Pattern { get; init; }
        public required int Left { get; init; }
        public required int Right { get; init; }
        /// <summary>Erste und letzte Spalte der Sammelstrasse.</summary>
        public required int From { get; init; }
        public required int To { get; init; }
        public required int Order { get; init; }
        /// <summary>Hoechstens so viele Maschinen, auch wenn mehr Platz haetten.</summary>
        public int Target { get; init; }
        /// <summary>Erst die Schaetzung, nach <see cref="refine"/> die richtige Zahl.</summary>
        public int Capacity { get; set; }
        public bool Refined { get; set; }
        /// <summary>Reihen von links und rechts fuellen je eine Spur; false, wenn die Verlegung das nicht hergab.</summary>
        public bool TwoLanes { get; set; } = true;
        /// <summary>Freie Zeilen zwischen Reihen und Stationen: Dort kommen Rohre zu Anlagen links der Gleise durch.</summary>
        public int Lift { get; set; }
        /// <summary>Anlagen mit Rohren stehen beim naechstbesten Gang statt alle beim untersten.</summary>
        public bool Spread { get; init; }
        public int Machines { get; set; }
        public List<Band> Bands { get; set; } = new List<Band>();
        public Flow? Flow { get; set; }
        public Ground? Ground { get; set; }
    }

    /// <summary>Ein Belt der Sammelstrasse, der mehrere Gaenge bedient.</summary>
    /// <param name="StopOf">Haltestelle je Ware des Belts.</param>
    private sealed record Trunk(BeltLine Line, int Index, List<End> Ends, Dictionary<LayoutWare, int> StopOf);

    /// <summary>Wo ein Belt eines Gangs auf die Sammelstrasse trifft.</summary>
    private sealed record End(Band Band, int Aisle, AisleBelt Belt) {
        public int Y => Band.Top + Band.Aisles[Aisle].Top + Belt.End.Y;
        public int Served => Belt.Served;
    }

    private sealed record Flow(List<Trunk> Trunks, List<Stop> Stops);

    public LayoutResult? Solve() {
        LayoutResult? best = solve(LinePlan.Shared(main));
        if(best != null || Failure is not ("too_many_solids" or "inserter_limit")) return best;
        // An der Maschine ist kein Platz fuer so viele Belts, also kommen die Zutaten gemischt auf einen Ring.
        List<LinePlan> loops = LinePlan.Loops(main);
        if(loops.Count == 0) return null;
        if(clock.Elapsed > limit) {
            Failure = "timeout";
            return null;
        }
        Attempts.Clear();
        Failure = null;
        return solve(loops);
    }

    private LayoutResult? solve(List<LinePlan> plans) {
        List<RowPattern> patterns = RowPattern.All(main, plans);
        if(patterns.Count == 0) {
            Failure = plans.Count == 0 ? "too_many_solids" : "open_sides";
            return null;
        }
        patterns = patterns.AsParallel().AsOrdered().WithDegreeOfParallelism(parallel).SelectMany(aisles.Spaced).ToList();
        if(patterns.Count == 0) count("crowded_aisle");
        // Beim allerersten Aufruf laedt das System hier noch Programmteile nach, das soll der Suche nicht fehlen.
        clock.Restart();
        int top = request.Machines ?? Math.Min(Math.Min(request.AtMost, supplied()), roomFor());
        List<Candidate> all = patterns.SelectMany(columns).ToList();
        LayoutResult? best = request.Machines != null ? first(all, top) : most(all, top);
        cancel.ThrowIfCancellationRequested();
        if(best != null) return best;
        if(clock.Elapsed > limit) count("timeout");
        Failure = new[] { "no_route", "no_power", "no_drain_space", "no_plant_space", "timeout", "no_space", "too_many_stations", "belt_limit", "crowded_aisle" }
            .FirstOrDefault(Attempts.ContainsKey) switch {
            "no_power" => "no_route",
            "no_drain_space" or "no_plant_space" or null => "no_space",
            "crowded_aisle" => "inserter_limit",
            string reason => reason
        };
        return null;
    }

    /// <summary>Mehr Maschinen beliefern die Haltestellen einer Zelle nicht, wie auch immer sie stehen.</summary>
    private int supplied() {
        List<LayoutWare> wares = main.Wares.Where(w => w.Station).ToList();
        bool enough(int n) => StationBlockBuilder.Holds(wares.Where(w => !w.Fluid).Sum(w => (int)Math.Ceiling(n * w.PerMachine / parts.StationPerSecond - 1e-6)),
            wares.Count(w => w.Fluid), request.CellsHigh);
        int low = 1, high = 4000;
        while(high - low > 1) {
            int middle = (low + high) / 2;
            if(enough(middle)) low = middle;
            else high = middle;
        }
        return low;
    }

    /// <summary>Fuer mehr Maschinen reicht die Flaeche nicht, wenn auch noch alle Anlagen hinein muessen.</summary>
    private int roomFor() {
        if(request.Plants == null) return int.MaxValue;
        Dictionary<string, List<double>> none = new Dictionary<string, List<double>>();
        int field = (width - 2 * margin) * (height - 2 * margin), own = main.Views.Min(v => v.Width * v.Height);
        bool enough(int n) => request.Plants(n, none).Sum(o => o.Count * o.Shapes.Min(s => s.Width * s.Height)) + n * own <= field;
        int low = 1, high = 2;
        // Von unten her, denn grosse Anlagen sind aufwendig zu zeichnen.
        while(enough(high)) (low, high) = (high, high * 2);
        while(high - low > 1) {
            int middle = (low + high) / 2;
            if(enough(middle)) low = middle;
            else high = middle;
        }
        return low;
    }

    // Vorne liegt, was mehr Maschinen verspricht; bei fester Zahl der einfachste Aufbau.
    private PriorityQueue<Candidate, (int, int)> queueFor(List<Candidate> all, int target) {
        PriorityQueue<Candidate, (int, int)> queue = new PriorityQueue<Candidate, (int, int)>();
        foreach(Candidate c in all) {
            enqueue(queue, new Candidate {
                Pattern = c.Pattern, Left = c.Left, Right = c.Right, From = c.From, To = c.To, Order = c.Order, Spread = c.Spread,
                Target = target, Capacity = Math.Min(c.Capacity, target)
            });
        }
        return queue;
    }

    private void enqueue(PriorityQueue<Candidate, (int, int)> queue, Candidate c) =>
        queue.Enqueue(c, request.Machines == null ? (-c.Capacity, c.Order) : (c.Order, -c.Capacity));

    // Zaehlt den Kandidaten aus oder baut ihn. True, wenn er danach noch einmal drankommen soll.
    private bool advance(Candidate c, out LayoutResult? result) {
        result = null;
        if(!c.Refined) {
            refine(c);
            return c.Flow != null;
        }
        result = build(c);
        // Gescheitert mit einer Idee, was sich aendern laesst.
        return result == null && !c.Refined;
    }

    /// <summary>Der einfachste Aufbau, der aufgeht. Gleiche Anfrage, gleiches Ergebnis, solange die Zeit reicht.</summary>
    private LayoutResult? first(List<Candidate> all, int machines) {
        PriorityQueue<Candidate, (int, int)> queue = queueFor(all, machines);
        while(queue.Count > 0 && clock.Elapsed < limit) {
            cancel.ThrowIfCancellationRequested();
            List<Candidate> batch = new List<Candidate>();
            while(batch.Count < parallel && queue.TryDequeue(out Candidate? c, out _)) batch.Add(c);
            LayoutResult?[] results = new LayoutResult?[batch.Count];
            bool[] again = new bool[batch.Count];
            Parallel.For(0, batch.Count, i => again[i] = advance(batch[i], out results[i]));
            if(results.FirstOrDefault(r => r != null) is LayoutResult found) return found;
            for(int i = 0; i < batch.Count; i++) {
                if(again[i]) enqueue(queue, batch[i]);
            }
        }
        return null;
    }

    /// <summary>
    /// So viele Maschinen wie moeglich. Die groessten Varianten gehen sich oft nicht aus oder brauchen zu lange.
    /// Deshalb laeuft die Suche fuer mehrere Ziele zugleich: Die kleinen bringen schnell ein Ergebnis, und von dort
    /// tastet sie sich nach oben, solange Zeit ist.
    /// </summary>
    private LayoutResult? most(List<Candidate> all, int top) {
        if(all.Count == 0) return null;
        // Nur geschaetzt; beim Auszaehlen koennen es auch mehr werden.
        int highest = Math.Min(top, all.Max(c => c.Capacity));
        SortedDictionary<int, PriorityQueue<Candidate, (int, int)>> open = new SortedDictionary<int, PriorityQueue<Candidate, (int, int)>>();
        foreach(double part in request.Plants == null ? new[] { 1, 0.75, 0.5, 0.3, 0.15 } : new[] { 1, 0.6, 0.35, 0.2, 0.1 }) {
            int target = part == 1 ? top : (int)Math.Ceiling(highest * part);
            if(!open.ContainsKey(target)) open[target] = queueFor(all, target);
        }
        LayoutResult? best = null;
        int running = 0, turn = 0;
        object gate = new object();
        bool finished() => clock.Elapsed > limit || cancel.IsCancellationRequested || best != null && top - best.Machines <= best.Machines / 50;
        // Zwischen dem besten Ergebnis und dem naechsten Ziel ist vielleicht noch etwas zu holen.
        void between(int above) {
            above = Math.Min(above, highest + 1);
            int middle = (floor + above) / 2;
            if(middle > floor && above - floor > floor / 50 && !open.Keys.Any(k => k > floor && k < above)) open[middle] = queueFor(all, middle);
        }
        (Candidate C, PriorityQueue<Candidate, (int, int)> Queue)? next() {
            while(open.Count > 0) {
                KeyValuePair<int, PriorityQueue<Candidate, (int, int)>> pick = open.ElementAt(turn++ % open.Count);
                if(pick.Value.TryDequeue(out Candidate? c, out _) && c.Capacity > floor) return (c, pick.Value);
                // Was hinter ihm kommt, ist nicht groesser. Laufende Kandidaten duerfen aber noch zurueck.
                pick.Value.Clear();
                if(running == 0 || pick.Key <= floor) {
                    open.Remove(pick.Key);
                    if(pick.Key > floor) between(pick.Key);
                } else if(open.Values.All(q => q.Count == 0)) return null;
            }
            return null;
        }
        Parallel.For(0, parallel, new ParallelOptions { MaxDegreeOfParallelism = parallel }, _ => {
            while(true) {
                (Candidate C, PriorityQueue<Candidate, (int, int)> Queue)? job;
                lock(gate) {
                    while((job = finished() ? null : next()) == null) {
                        if(running == 0 || finished()) return;
                        Monitor.Wait(gate, 20);
                    }
                    running++;
                }
                bool again = advance(job.Value.C, out LayoutResult? result);
                lock(gate) {
                    running--;
                    if(again) {
                        enqueue(job.Value.Queue, job.Value.C);
                        highest = Math.Max(highest, job.Value.C.Capacity);
                    }
                    if(result != null && result.Machines > floor) {
                        (best, floor) = (result, result.Machines);
                        foreach(int done in open.Keys.Where(k => k <= floor).ToList()) open.Remove(done);
                        between(open.Keys.DefaultIfEmpty(top).First());
                    }
                    Monitor.PulseAll(gate);
                }
            }
        });
        return best;
    }

    private bool count(string what) {
        lock(Attempts) Attempts[what] = Attempts.GetValueOrDefault(what) + 1;
        return false;
    }

    // --------------------------------------------------------------- Groesse

    /// <summary>Alle Aufteilungen der Breite in Reihen links, Sammelstrasse und Reihen rechts.</summary>
    private IEnumerable<Candidate> columns(RowPattern p) {
        int step = p.Length + p.Gap, longest = beltLimit(p);
        if(longest == 0) {
            count("belt_limit");
            yield break;
        }
        (int rows, int aisleWidth) = aisles.Measure(p, longest);
        int right = width - margin - 1, rough = height - 2 * margin - 30;
        // Auch wenn alles auf einen Belt passt, braucht jede Ware ihre Spur nach oben.
        int least = 1 + p.Plan.Lines.Count + main.Wares.Count(w => w.Fluid);
        for(int r = 0; ; r++) {
            int edge = right - (r > 0 ? p.Span(r) + AisleSolver.Lead : 0);
            if(edge < rightOfStations + least) yield break;
            int most = (edge - least - AisleSolver.Lead - margin + 1 + p.Gap) / step;
            // Kleine Maschinen brauchen mehr Schritte, bis die Sammelstrasse spuerbar breiter wird.
            int spare = request.Plants == null ? Math.Max(2, 24 / step) : Math.Max(4, 48 / step);
            for(int l = most; l >= Math.Max(0, most - spare); l--) {
                if(l == 0 && r == 0) continue;
                int from = l == 0 ? Math.Max(margin, edge - 40) : margin + p.Span(l) + AisleSolver.Lead;
                int perRow = Math.Min(l, longest) + Math.Min(r, longest);
                if(l > longest + 1 && r == 0) continue;
                int stacked(int space) => rows < 3 ? rows : Math.Max(1, space * 2 / (2 * p.Depth + aisleWidth) + 1);
                int capacity = Math.Min(l, longest) * stacked(rough) + Math.Min(r, longest) * stacked(rough + 30);
                if(perRow == 0) continue;
                // Bei fester Maschinenzahl gewinnt der einfachste Aufbau mit etwas Luft in der Sammelstrasse.
                int order = p.Plan.Lines.Count(x => x.Far) * 2 + p.Plan.Lines.Count(x => x.Wares.Count > 1) * 3 + (r > 0 ? 4 : 0)
                    + (most - l) * 3 + Math.Max(0, 6 + least - (edge - from)) + p.Views[0].Direction
                    // In einem breiten Block liegt die Sammelstrasse besser in der Mitte als weit weg von den Stationen.
                    + Math.Max(0, from - rightOfStations) / 16;
                // Welche Verteilung der Anlagen aufgeht, laesst sich vorher nicht sagen.
                foreach(bool spread in request.Plants == null ? new[] { false } : new[] { true, false }) {
                    yield return new Candidate {
                        Pattern = p, Left = Math.Min(l, longest), Right = Math.Min(r, longest), From = from, To = edge, Order = order, Capacity = capacity, Spread = spread
                    };
                }
            }
        }
    }

    /// <summary>So viele Maschinen einer Reihe schaffen die Belts des Gangs, den sie sich mit der Nachbarreihe teilt.</summary>
    private int beltLimit(RowPattern p) {
        int most = int.MaxValue;
        foreach(BeltLine line in p.Plan.Lines) {
            if(line.Loop) {
                double share = line.BusiestLane();
                most = Math.Min(most, Math.Max((int)(ringLane / 2 / share + 1e-6), share <= ringLane + 1e-6 ? 1 : 0));
                continue;
            }
            double each = line.Wares.Max(w => w.PerMachine);
            // Jede Reihe legt auf ihre eigene Spur ab, Zutaten teilen sich beide Reihen.
            most = Math.Min(most, (int)((line.Output ? lane : line.Wares.Count > 1 ? lane / 2 : spread / 2) / each + 1e-6));
        }
        return most;
    }

    private double lane => parts.BeltPerSecond / 2 * 0.95;
    private double full => Math.Min(parts.BeltPerSecond * 0.95, parts.StationPerSecond);
    // Ganz ausgereizt bekommen die letzten Maschinen eines verzweigten Belts zu wenig ab.
    private double spread => parts.StationPerSecond * 0.93;
    // Ein Ring faehrt nur, solange er Luecken hat, und auch hinter der letzten Maschine muss noch von allem etwas da sein.
    private double ringLane => parts.BeltPerSecond / 2 * 0.55;

    /// <summary>Stellt die Reihen wirklich zusammen und zaehlt, wie viele Maschinen neben den Stationen Platz haben.</summary>
    private void refine(Candidate c) {
        c.Refined = true;
        c.Capacity = 0;
        List<Stop> stops = main.Wares.Where(w => w.Station).Select(w => new Stop(w, 0)).ToList();
        int wanted = c.Target;
        for(int round = 0; round < 40; round++) {
            Ground? ground = groundFor(stops);
            if(ground == null) return;
            // Links ist nur oberhalb der Stationen Platz, rechts auf der ganzen Hoehe.
            Stack left = stack(c.Pattern, Dir.West, c.Left, ground.TopLimit - c.Lift, c.From - AisleSolver.Lead - c.Pattern.Span(c.Left) < corner, false);
            bool wide = c.To + AisleSolver.Lead + c.Pattern.Span(c.Right) >= width - corner;
            Stack right = stack(c.Pattern, Dir.East, c.Right, height - margin - 1, wide, wide);
            int capacity = left.Capacity + right.Capacity;
            int machines = Math.Min(capacity, wanted);
            bool fewer() {
                if(request.Machines != null || machines < 8) return false;
                wanted = machines - Math.Max(1, machines / 12);
                return true;
            }
            if(machines == 0 || (request.Machines != null && capacity < wanted)) {
                if(capacity > 0) lock(Attempts) Fits = Math.Max(Fits ?? 0, capacity);
                count("no_space");
                return;
            }
            List<Band> bands = new List<Band>();
            int rest = machines;
            if(!fill(c, Dir.West, left, ref rest, bands) || !fill(c, Dir.East, right, ref rest, bands)) return;
            Flow? flow = flowFor(bands, ground.TopLimit, c.TwoLanes);
            if(flow == null) {
                // Zu viele Haltestellen
                if(!fewer()) return;
                continue;
            }
            Ground? exact = groundFor(flow.Stops);
            if(exact == null) return;
            if(exact.TopLimit < ground.TopLimit) {
                // Mehr Haltestellen als angenommen, also weniger Platz: noch einmal damit.
                stops = flow.Stops;
                continue;
            }
            // Aussichtslos, wenn an der engsten Stelle mehr Belts nebeneinander laufen als Spuren da sind. Rohre koennen darunter durch.
            if(busiest(flow, exact.TopLimit) > c.To - c.From + 1) {
                count("no_route");
                if(!fewer()) return;
                continue;
            }
            (c.Bands, c.Flow, c.Ground, c.Machines, c.Capacity) = (bands, flow, exact, machines, machines);
            return;
        }
    }

    private static int busiest(Flow flow, int station) {
        List<(int From, int To)> spans = flow.Trunks.Select(t => (Math.Min(station, t.Ends.Min(e => e.Y)), Math.Max(station, t.Ends.Max(e => e.Y)))).ToList();
        return spans.Count == 0 ? 0 : spans.SelectMany(s => new[] { s.From, s.To }).Max(y => spans.Count(s => s.From < y && s.To >= y));
    }

    private bool holds(List<Stop> stops) =>
        StationBlockBuilder.Holds(stops.Count(s => !s.Ware.Fluid), stops.Count(s => s.Ware.Fluid), request.CellsHigh) || count("too_many_stations");

    private Ground? groundFor(List<Stop> stops) {
        if(!holds(stops)) return null;
        string key = string.Join("|", stops.Select(s => s.Ware.Key + s.Index));
        lock(grounds) {
            if(!grounds.TryGetValue(key, out (List<Stop>, Ground Ground) g)) grounds[key] = g = (stops, prepare(stops));
            return g.Ground;
        }
    }

    /// <summary>Reihen uebereinander; am Gleisring kann der obersten oder untersten eine Maschine in der Ecke fehlen.</summary>
    private sealed record Stack(int Rows, int First, int PerRow, int Bottom, bool ClipTop, bool ClipBottom) {
        /// <param name="row">Von unten gezaehlt.</param>
        public int At(int row) => PerRow - (row == 0 && ClipBottom || row == Rows - 1 && ClipTop ? 1 : 0);
        public int Capacity => Enumerable.Range(0, Rows).Sum(At);
    }

    /// <param name="top">Die Reihen reichen oben bis in eine Ecke des Gleisrings.</param>
    /// <param name="bottom">Dasselbe unten.</param>
    private Stack stack(RowPattern p, int along, int perRow, int lowest, bool cornerTop, bool cornerBottom) {
        (int rows, int first) = most(p, along, perRow, lowest - margin + 1);
        Stack full = new Stack(rows, first, perRow, lowest, cornerTop, cornerBottom);
        if(!cornerTop && !cornerBottom) return full;
        // Entweder fehlt dort eine Maschine, oder der ganze Stapel haelt Abstand.
        int away = corner - margin;
        (rows, first) = most(p, along, perRow, lowest - margin + 1 - (cornerTop ? away : 0) - (cornerBottom ? away : 0));
        Stack apart = new Stack(rows, first, perRow, lowest - (cornerBottom ? away : 0), false, false);
        return apart.Capacity >= full.Capacity ? apart : full;
    }

    /// <summary>Wie viele Reihen uebereinander passen und welche Seite des Musters dann oben liegt.</summary>
    private (int Rows, int First) most(RowPattern p, int along, int machines, int space) {
        (int Rows, int First, int Height) best = (0, 0, 0);
        if(machines == 0) return (0, 0);
        for(int first = 0; first < 2; first++) {
            int used = aisles.Solve(p, first, along, 0, machines)?.Width ?? 9999;
            for(int rows = 1; used < 9999; rows++) {
                int side = (first + rows) % 2;
                used += p.Depth;
                int closed = used + (aisles.Solve(p, side, along, machines, 0)?.Width ?? 9999);
                if(closed > space) break;
                if(rows > best.Rows || rows == best.Rows && closed < best.Height) best = (rows, first, closed);
                used += aisles.Solve(p, side, along, machines, machines)?.Width ?? 9999;
            }
        }
        if(best.Rows == 0) count(aisles.Solve(p, 0, along, 0, machines) == null || aisles.Solve(p, 1, along, machines, 0) == null ? "crowded_aisle" : "no_space");
        return (best.Rows, best.First);
    }

    /// <summary>Fuellt die Reihen von unten nach oben; die Reihen am Rand der Sammelstrasse zuerst.</summary>
    private bool fill(Candidate c, int along, Stack stack, ref int rest, List<Band> bands) {
        List<int> rows = new List<int>();
        while(rest > 0 && rows.Count < stack.Rows) {
            int here = Math.Min(rest, stack.At(rows.Count));
            rows.Insert(0, here);
            rest -= here;
        }
        if(rows.Count == 0) return true;
        // Fehlen oben Reihen, beginnt der Stapel entsprechend spaeter im Muster.
        Band band = new Band {
            Pattern = c.Pattern, Along = along, Rows = rows, First = (stack.First + stack.Rows - rows.Count) % 2,
            Edge = along == Dir.West ? c.From - AisleSolver.Lead - 1 : c.To + AisleSolver.Lead + 1
        };
        int y = 0;
        for(int i = 0; i <= rows.Count; i++) {
            Aisle? aisle = aisles.Solve(c.Pattern, band.SideOf(i), along, i > 0 ? rows[i - 1] : 0, i < rows.Count ? rows[i] : 0);
            if(aisle == null) return count("crowded_aisle");
            band.Aisles.Add((aisle, y));
            y += aisle.Width;
            if(i == rows.Count) break;
            band.RowTops.Add(y);
            y += c.Pattern.Depth;
        }
        band.Height = y;
        band.Top = stack.Bottom - y + 1;
        if(band.Top < margin) return count("no_space");
        bands.Add(band);
        return true;
    }

    // --------------------------------------------------------------- Mengen

    /// <summary>
    /// Verteilt die Gaenge auf Belts der Sammelstrasse und diese auf Haltestellen; null, wenn es zu viele werden.
    /// </summary>
    /// <param name="twoLanes">Was von links kommt, fuellt eine Spur, was von rechts kommt, die andere.</param>
    private Flow? flowFor(List<Band> bands, int station, bool twoLanes) {
        List<Trunk> trunks = new List<Trunk>();
        List<Stop> outputs = new List<Stop>(), inputs = new List<Stop>();
        RowPattern p = bands[0].Pattern;
        foreach(BeltLine line in p.Plan.Lines) {
            // Von unten nach oben, links und rechts gemischt: So bleibt jeder Strang ein kurzes Stueck.
            List<End> ends = bands.SelectMany(b => b.Aisles.SelectMany((a, i) => a.Aisle.Belts.Where(x => x.Line == line).Select(x => new End(b, i, x))))
                .OrderByDescending(e => e.Y).ToList();
            // Eine Schlange geht links hinauf und rechts wieder hinunter, ein Ring umgekehrt: Er kommt unten aus den Auffahrten.
            if(line.Snake) ends = ends.Where(e => e.Band.Along == Dir.West).Concat(ends.Where(e => e.Band.Along == Dir.East).Reverse()).ToList();
            if(line.Loop) ends.Reverse();
            double loadOf(End end, LayoutWare w) => end.Served * w.PerMachine;
            bool fits(List<End> group) {
                if(line.Loop) return group.Sum(e => e.Served) * line.BusiestLane() <= ringLane + 1e-6;
                List<double> loads = group.Select(e => line.Wares.Max(w => loadOf(e, w))).ToList();
                if(group.Count == 1) return true;
                if(!line.Output) return loads.Sum() <= (line.Wares.Count > 1 ? lane : spread) + 1e-6;
                if(!twoLanes) return loads.Sum() <= lane + 1e-6;
                // Der fernste Gang faehrt geradeaus weiter und fuellt beide Spuren, alle anderen fahren seitlich auf.
                int first = Enumerable.Range(0, group.Count).MaxBy(i => Math.Abs(group[i].Y - station));
                double[] lanes = { loads[first] / 2, loads[first] / 2 };
                for(int i = 0; i < group.Count; i++) if(i != first) lanes[group[i].Band.Along == Dir.West ? 0 : 1] += loads[i];
                return lanes.Max() <= lane + 1e-6 && loads.Sum() <= full + 1e-6;
            }
            List<List<End>> groups = new List<List<End>>();
            foreach(End end in ends) {
                if(groups.Count > 0 && fits(groups[^1].Append(end).ToList())) groups[^1].Add(end);
                else groups.Add(new List<End> { end });
            }
            if(line.Loop && groups.Any(g => !fits(g))) {
                count("belt_limit");
                return null;
            }
            List<Trunk> mine = groups.Select((g, i) => new Trunk(line, i, g, new Dictionary<LayoutWare, int>())).ToList();
            foreach(LayoutWare w in line.Wares) {
                int stop = -1, at = 0;
                double carried = double.MaxValue;
                foreach(Trunk t in mine) {
                    double load = t.Ends.Sum(e => loadOf(e, w));
                    // An eine Lieferstation passen zwei Straenge, je Spur einer.
                    if(!w.Station && line.Output || carried + load > parts.StationPerSecond + 1e-6 || line.Output && (at == 2 || load > lane + 1e-6)) {
                        stop++;
                        (carried, at) = (0, 0);
                    }
                    if(line.Output && load > lane + 1e-6) at = 1;
                    t.StopOf[w] = stop;
                    carried += load;
                    at++;
                }
                if(w.Scarce && stop > 0) {
                    // Durch die Anlage einer Rueckkopplung faehrt das Produkt durch, davon kann es nur eine geben.
                    count("belt_limit");
                    return null;
                }
                if(w.Station) (line.Output ? outputs : inputs).AddRange(Enumerable.Range(0, stop + 1).Select(i => new Stop(w, i)));
            }
            trunks.AddRange(mine);
        }
        List<Stop> stops = outputs.OrderBy(s => main.Wares.IndexOf(s.Ware)).ToList();
        stops.InsertRange(outputs.Count, main.Wares.Where(w => w.Fluid && w.Station && !w.Output).Select(w => new Stop(w, 0)));
        stops.InsertRange(0, main.Wares.Where(w => w.Fluid && w.Station && w.Output).Select(w => new Stop(w, 0)));
        // Waren fuer einen gemeinsamen Belt stehen untereinander.
        stops.AddRange(inputs.OrderBy(s => s.Index).ThenBy(s => p.Plan.Lines.FindIndex(l => !l.Output && l.Wares.Contains(s.Ware))));
        return holds(stops) ? new Flow(trunks, stops) : null;
    }

    // --------------------------------------------------------------- Bauen

    /// <summary>
    /// Der Anfang eines <see cref="BeltLine.Loop"/>: ein Stueck Belt neben den Stationen, auf das jede Zutat von der Seite
    /// auffaehrt.
    /// </summary>
    /// <param name="In">Oberstes Tile, dort kommt der Ring zurueck.</param>
    /// <param name="Out">Das Tile hinter dem untersten.</param>
    /// <param name="Gates">Das letzte Tile der Auffahrt je Ware; es sperrt, wenn genug davon auf dem Ring ist.</param>
    private sealed record Ring(Trunk Trunk, Tile In, Tile Out, Dictionary<LayoutWare, Crossing> Gates);

    /// <summary>Alles, was beim Bauen eines Kandidaten zusammengetragen wird.</summary>
    private sealed class Site {
        public required Router Router { get; init; }
        public required LayoutResult Result { get; init; }
        public List<Net> Nets { get; } = new List<Net>();
        public HashSet<Tile> KeepFree { get; } = new HashSet<Tile>();
        public List<List<Tile>> Poles { get; } = new List<List<Tile>>();
        /// <summary>Masten, neben die noch eine Lampe gehoert.</summary>
        public List<Tile> Unlit { get; } = new List<Tile>();
        /// <summary>Wo eine Anlage ein Item ausgibt; braucht eine Ware mehrere Anlagen, zaehlt die Nummer sie durch.</summary>
        public Dictionary<(string Item, int Index), Crossing> Made { get; } = new Dictionary<(string, int), Crossing>();
        public List<Ring> Rings { get; } = new List<Ring>();
        /// <summary>Wo das Produkt in die Anlage faehrt, die sich davon bedient.</summary>
        public BeltGoal? Feedback { get; set; }

        public Net Net(string name, NetKind kind) {
            Net? net = Nets.FirstOrDefault(n => n.Name == name);
            if(net != null) return net;
            net = new Net { Id = Nets.Count + 1, Name = name, Kind = kind, LaneLimit = LaneLimit };
            Nets.Add(net);
            return net;
        }

        public required double LaneLimit { get; init; }
    }

    private LayoutResult? build(Candidate c) {
        Flow flow = c.Flow!;
        Ground ground = c.Ground!;
        c.Flow = null;
        Site site = new Site {
            Router = new Router(parts.BeltReach, parts.PipeReach, width, height),
            LaneLimit = parts.BeltPerSecond / 2 * 0.97,
            Result = new LayoutResult {
                Rows = c.Bands.Sum(b => b.Rows.Count), Rings = flow.Trunks.Count(t => t.Line.Loop), Machines = c.Machines, Stops = flow.Stops,
                Variant = $"dense {c.Pattern.Plan.Name} dir{c.Pattern.Views[0].Direction}{(c.Pattern.Views[0].Mirror ? "m" : "")} {string.Join("+", c.Bands.Select(b => $"{b.Rows.Count}x{b.Rows[^1]}"))} bus{c.From}-{c.To}"
            }
        };
        Router router = site.Router;
        for(int x = 0; x < width; x++) {
            for(int y = 0; y < height; y++) {
                bool field = x >= margin && x < width - margin && y >= margin && y < height - margin
                    && (y <= ground.TopLimit || x >= rightZone || c.Lift > 0 && x < leftOfStations && y < height - 20);
                if(!field || ground.Taken[x, y]) router.Block(new Tile(x, y));
            }
        }
        // Rohre der Stationen zuerst, sie sind der Ausgangspunkt ihres Netzes.
        foreach(LayoutWare w in main.Wares.Where(w => w.Fluid)) {
            Net net = site.Net(w.Key, NetKind.Pipe);
            if(!w.Station) continue;
            Terminal t = ground.Terminals.First(t => t.Stop.Ware == w);
            net.Ports.Add(new List<Crossing> { new Crossing(t.At, Dir.East) });
            router.OwnEdge(t.At, Dir.East, net.Id);
        }
        int number = 0;
        foreach(Band b in c.Bands) {
            if(!place(b, site, ref number)) {
                count("no_space");
                return null;
            }
        }
        if(!placeRings(c, flow, ground, site)) {
            count("no_space");
            return null;
        }
        if(!placePlants(c, flow, ground, site)) {
            count("no_plant_space");
            if(c.Lift == 0) (c.Lift, c.Refined) = (2, false);
            return null;
        }
        if(!connect(c, flow, ground, site)) {
            count("no_space");
            return null;
        }
        if(!placeDrains(c, flow, site)) {
            count("no_drain_space");
            return null;
        }
        // Vor dem Verlegen, und am liebsten in der Spalte direkt an den Maschinen: Dort laeuft sonst kaum etwas.
        List<Tile> relays = new List<Tile>();
        List<Tile> grid = ground.Poles.Select(p => new Tile((int)Math.Floor(p.X), (int)Math.Floor(p.Y))).ToList();
        bool free(Tile t) => router.IsFree(t) && !site.KeepFree.Contains(t);
        bool aside(Tile t) => free(t) && (t.X < c.From || t.X > c.To || t.Y > ground.TopLimit && t.X < rightOfStations);
        if(!LayoutTools.Join(parts, grid, site.Poles, router, aside, relays) && !LayoutTools.Join(parts, grid.Concat(relays).ToList(), site.Poles, router, free, relays)) {
            count("no_power");
            return null;
        }
        foreach(Tile t in relays) site.Result.Entities.Add(LayoutTools.Single(parts.Pole, t, 0));
        site.Nets.RemoveAll(n => n.Empty);
        // Sonst verbraucht ein aussichtsloser Versuch die Zeit aller anderen.
        TimeSpan until = request.Machines == null && request.Plants != null ? clock.Elapsed + limit / 6 : limit;
        if(!router.Route(site.Nets, 60, () => clock.Elapsed > until || clock.Elapsed > limit || cancel.IsCancellationRequested || c.Machines <= floor)) {
            count("no_route");
            count("stuck " + router.Stuck);
            // Ein Produkt-Belt fand keine Auffahrt auf die richtige Spur: noch einmal mit nur einer.
            if(c.TwoLanes && router.Stuck?.StartsWith("deliver:", StringComparison.Ordinal) == true) (c.TwoLanes, c.Refined) = (false, false);
            return null;
        }
        foreach(Net net in site.Nets) foreach(Piece p in net.Pieces) site.Result.Entities.Add(LayoutTools.Entity(parts, p));
        site.Result.Lamps.AddRange(LayoutTools.Lamps(parts, relays.Concat(site.Unlit), router.IsFree));
        return site.Result;
    }

    /// <summary>Setzt Maschinen und fertige Gaenge eines Stapels; false, wenn dort schon etwas steht.</summary>
    /// <param name="number">Zaehlt die Maschinen durch, siehe <see cref="MachineSlot"/>.</param>
    private bool place(Band b, Site site, ref int number) {
        Router router = site.Router;
        List<Tile> area = new List<Tile>();
        for(int i = 0; i < b.Aisles.Count; i++) {
            (Aisle aisle, int top) = b.Aisles[i];
            int span = b.Pattern.Span(Math.Max(i > 0 ? b.Rows[i - 1] : 0, i < b.Rows.Count ? b.Rows[i] : 0));
            for(int u = -AisleSolver.Lead; u < span; u++) {
                for(int v = 0; v < aisle.Width; v++) area.Add(new Tile(b.Edge + u * Dir.Dx[b.Along], b.Top + top + v));
            }
        }
        for(int r = 0; r < b.Rows.Count; r++) {
            for(int x = 0; x < b.Pattern.Span(b.Rows[r]); x++) {
                for(int y = 0; y < b.Pattern.Depth; y++) area.Add(new Tile(b.Left(r) + x, b.Top + b.RowTops[r] + y));
            }
        }
        if(area.Any(router.IsBlocked)) return false;
        foreach(Tile t in area) router.Block(t);

        for(int r = 0; r < b.Rows.Count; r++) {
            // Die unterste Reihe liegt den Stationen am naechsten, mit ihr faengt ein Teilausbau an.
            int below = number + b.Rows.Skip(r + 1).Sum();
            MachineView view = b.Pattern.Views[b.SideOf(r)];
            int towards = Dir.Opposite(b.Along);
            for(int m = 0; m < b.Rows[r]; m++) {
                Tile corner = new Tile(b.Left(r) + m * (b.Pattern.Length + b.Pattern.Gap), b.Top + b.RowTops[r]);
                JsonObject extra = b.Pattern.Step.MachineExtra?.DeepClone().AsObject() ?? new JsonObject();
                if(b.Pattern.Step.Recipe != null) extra["recipe"] = b.Pattern.Step.Recipe;
                if(view.Mirror) extra["mirror"] = true;
                site.Result.Entities.Add(new LayoutEntity(b.Pattern.Step.Building, corner.X + view.Width / 2.0, corner.Y + view.Height / 2.0, view.Direction * 4, extra,
                    new MachineSlot(null, below + (b.Along == Dir.West ? b.Rows[r] - 1 - m : m), view.Width, view.Height)));
                bool first = b.Along == Dir.West ? m == b.Rows[r] - 1 : m == 0;
                HashSet<int> chained = new HashSet<int>();
                foreach(MachinePort p in view.Ports) {
                    Tile outside = new Tile(corner.X + p.X, corner.Y + p.Y);
                    if(p.Fluid != null && b.Pattern.SideOf[p.Group] == RowPattern.Chain) {
                        Net net = site.Net((p.Output ? "deliver:" : "request:") + p.Fluid, NetKind.Pipe);
                        router.OwnEdge(outside, p.Dir, net.Id);
                        // Das Fluid laeuft durch die ganze Reihe, die erste Maschine haengt am Rohr.
                        if(!first || p.Dir != towards || !chained.Add(p.Group)) continue;
                        net.Ports.Add(new List<Crossing> { new Crossing(outside, p.Dir) });
                        for(int i = 0; i < 2; i++) site.KeepFree.Add(outside.Step(p.Dir, i));
                    } else if(!router.IsBlocked(outside)) {
                        router.ForbidEdge(outside, p.Dir);
                    }
                }
            }
        }
        number += b.Rows.Sum();
        foreach((Aisle aisle, int top) in b.Aisles) {
            Tile move(Tile t) => new Tile(t.X + b.Edge, t.Y + b.Top + top);
            foreach(LayoutEntity e in aisle.Entities) site.Result.Entities.Add(e with { X = e.X + b.Edge, Y = e.Y + b.Top + top });
            site.Result.Lamps.AddRange(aisle.Lamps.Select(move));
            foreach(Tile t in aisle.Poles) site.Result.Entities.Add(LayoutTools.Single(parts.Pole, move(t), 0));
            if(aisle.Poles.Count > 0) site.Poles.Add(aisle.Poles.Select(move).ToList());
            foreach((string ware, Tile outside, int dir) in aisle.Open) router.OwnEdge(move(outside), dir, site.Net(ware, NetKind.Pipe).Id);
            foreach((string ware, List<Crossing> at) in aisle.Exits) {
                site.Net(ware, NetKind.Pipe).Ports.Add(at.Select(x => new Crossing(move(x.At), x.Dir)).ToList());
                foreach(Crossing x in at) for(int i = 0; i < 2; i++) site.KeepFree.Add(move(x.At).Step(x.Dir, i));
            }
        }
        return true;
    }

    /// <summary>
    /// Stellt die Auffahrten der Ringe neben die Stationen, jede auf die Hoehe ihrer Station. Hinter jeder zaehlen die
    /// naechsten Belts, was dort liegt, und sperren sie, sobald es fuer ihre Ware reicht. So faehrt jede gleichmaessig
    /// verteilt; zaehlte man den ganzen Ring, kaeme sie als ein langer Klumpen nur einmal je Runde vorbei.
    /// </summary>
    private bool placeRings(Candidate c, Flow flow, Ground ground, Site site) {
        Router router = site.Router;
        List<LayoutEntity> entities = site.Result.Entities;
        // Vor der Auffahrt muss noch ein Splitter Platz haben, der zum naechsten Ring abzweigt.
        int x = rightZone + 4;
        foreach(Trunk t in flow.Trunks.Where(t => t.Line.Loop)) {
            Dictionary<LayoutWare, int> rows = t.Line.Wares.Where(w => !w.Made)
                .ToDictionary(w => w, w => ground.Terminals.First(g => g.Stop.Ware == w && g.Stop.Index == t.StopOf[w]).At.Y);
            int bottom = rows.Values.DefaultIfEmpty(height / 2).Max();
            foreach(LayoutWare w in t.Line.Wares.Where(w => w.Made)) rows[w] = bottom += meter;
            int top = rows.Values.Min() - 1;
            bottom += meter - 1;
            if(x + 2 > c.To || bottom >= height - margin) return false;
            IReadOnlyDictionary<LayoutWare, int> lanes = t.Line.Lanes();
            List<Tile> claimed = Enumerable.Range(top, bottom - top + 1).Select(y => new Tile(x, y)).ToList();
            claimed.AddRange(rows.Select(r => new Tile(lanes[r.Key] == 0 ? x - 1 : x + 1, r.Value)));
            if(claimed.Any(router.IsBlocked)) return false;
            foreach(Tile tile in claimed) router.Block(tile);

            Dictionary<int, LayoutWare> wareAt = rows.ToDictionary(r => r.Value, r => r.Key);
            Dictionary<LayoutWare, int> limits = limitsFor(t.Line, t.Ends.Sum(e => e.Served));
            Dictionary<LayoutWare, Crossing> gates = new Dictionary<LayoutWare, Crossing>();
            int counting = 0;
            for(int y = top; y <= bottom; y++) {
                if(wareAt.TryGetValue(y, out LayoutWare? w)) {
                    Crossing gate = lanes[w] == 0 ? new Crossing(new Tile(x - 1, y), Dir.East) : new Crossing(new Tile(x + 1, y), Dir.West);
                    entities.Add(LayoutTools.Single(parts.Belt, gate.At, gate.Dir, new JsonObject { ["control_behavior"] = new JsonObject {
                        ["circuit_enabled"] = true,
                        ["circuit_condition"] = new JsonObject { ["first_signal"] = new JsonObject { ["name"] = w.Name }, ["constant"] = limits[w], ["comparator"] = "<" }
                    } }));
                    gates[w] = gate;
                    counting = meter;
                }
                if(counting-- > 0) site.Result.Wires.Add(new LayoutWire(entities.Count - 1, redWire, entities.Count, redWire));
                entities.Add(LayoutTools.Single(parts.Belt, new Tile(x, y), Dir.South, counting < 0 ? null : new JsonObject {
                    ["control_behavior"] = new JsonObject { ["circuit_read_hand_contents"] = true, ["circuit_contents_read_mode"] = 1 }
                }));
            }
            site.Rings.Add(new Ring(t, new Tile(x, top), new Tile(x, bottom + 1), gates));
            x += ringPitch;
        }
        return true;
    }

    /// <summary>
    /// Wie viele Stueck jeder Ware auf <see cref="meter"/> Belts liegen sollen: genug fuer alle Maschinen am Ring und so viel
    /// Reserve wie moeglich, aber nie so dicht, dass er stockt.
    /// </summary>
    private Dictionary<LayoutWare, int> limitsFor(BeltLine line, int machines) {
        Dictionary<LayoutWare, int> limits = new Dictionary<LayoutWare, int>();
        foreach(IGrouping<int, KeyValuePair<LayoutWare, int>> lane in line.Lanes().GroupBy(l => l.Value)) {
            for(double reserve = 2.5; reserve > 1.1; reserve -= 0.05) {
                foreach(LayoutWare w in lane.Select(l => l.Key)) {
                    limits[w] = (int)Math.Ceiling(w.PerMachine * machines / (parts.BeltPerSecond / 8) * meter * reserve);
                }
                if(lane.Sum(l => limits[l.Key]) <= meter * 4 * 0.75) break;
            }
        }
        return limits;
    }

    private static string keyOf(Trunk t) => $"{(t.Line.Output ? "deliver" : "line")}:{t.Line.Name}#{t.Index}";

    private static string spillKey(LayoutWare w, int index) => $"spill:{w.Name}#{index}";

    /// <summary>Haengt die Belts der Gaenge an ihre Straenge und diese an die Stationen.</summary>
    private bool connect(Candidate c, Flow flow, Ground ground, Site site) {
        Router router = site.Router;
        Tile terminal(LayoutWare ware, int index) => ground.Terminals.First(t => t.Stop.Ware == ware && t.Stop.Index == index).At;
        bool claim(params Tile[] tiles) {
            if(tiles.Any(router.IsBlocked)) return false;
            foreach(Tile t in tiles) router.Block(t);
            return true;
        }
        bool meet(Tile at, int heading) {
            // Dahinter darf nichts liegen, sonst waere es kein reines Einfaedeln von den Seiten mehr.
            if(!claim(at, at.Step(Dir.Opposite(heading)))) return false;
            site.Result.Entities.Add(LayoutTools.Single(parts.Belt, at, heading));
            return true;
        }

        // Wo der Rueckweg einer Schlange den Gang verlaesst.
        Crossing backOf(End e) {
            int dir = Dir.Opposite(e.Belt.Dir);
            Tile from = new Tile(e.Belt.Back!.Value.X + e.Band.Edge, e.Band.Top + e.Band.Aisles[e.Aisle].Top + e.Belt.Back.Value.Y);
            return new Crossing(from.Step(dir), dir);
        }

        foreach(Trunk t in flow.Trunks) {
            Net net = site.Net(keyOf(t), t.Line.Output ? NetKind.BeltMerge : NetKind.BeltFan);
            double each = t.Line.Wares[0].PerMachine;
            foreach(End end in t.Ends) {
                int dir = end.Belt.Dir;
                Tile at = new Tile(end.Belt.End.X + end.Band.Edge, end.Y);
                if(t.Line.Snake && end != t.Ends[0]) {
                    // Der Rueckweg des vorigen Gangs ist der Hinweg des naechsten.
                    int number = t.Ends.IndexOf(end);
                    Net step = site.Net($"{keyOf(t)}~{number}", NetKind.BeltFan);
                    step.Sources.Add(backOf(t.Ends[number - 1]));
                    step.Goals.Add(BeltGoal.Into(at, dir));
                    continue;
                }
                if(!t.Line.Output) {
                    net.Goals.Add(BeltGoal.Into(at, dir));
                    continue;
                }
                net.Sources.Add(new Crossing(at.Step(dir), dir));
                // Ein Inserter legt auf die ferne Spur: was von oben kommt, auf die suedliche.
                double upper = end.Belt.Upper * each, lower = end.Belt.Lower * each;
                net.Loads.Add(end.Band.Along == Dir.West ? (lower, upper) : (upper, lower));
            }
        }

        int column = rightOfStations + 2;
        foreach(IGrouping<(LayoutWare Ware, int Stop), Trunk> group in flow.Trunks.Where(t => t.Line.Output && t.Line.Wares[0].Station)
            .GroupBy(t => (t.Line.Wares[0], t.StopOf[t.Line.Wares[0]]))) {
            Tile inlet = terminal(group.Key.Ware, group.Key.Stop);
            // Mehr als eine Spur traegt nur, wer geradeaus in die Station faehrt.
            bool heavy = group.Any(t => t.Ends.Sum(e => e.Served) * group.Key.Ware.PerMachine > lane + 1e-6);
            BeltGoal entrance = heavy ? new BeltGoal(inlet, 1 << Dir.West) : BeltGoal.Into(inlet, Dir.West);
            if(group.Key.Ware.Drains.Count > 0) {
                // Der Splitter bedient zuerst die Station; erst wenn sie voll ist, geht der Rest nach Sueden weg.
                Tile split = inlet.Step(Dir.East, 3), spill = split.Step(Dir.South).Step(Dir.West);
                if(!claim(split, split.Step(Dir.South), inlet.Step(Dir.East), inlet.Step(Dir.East, 2))) return false;
                site.Result.Entities.Add(LayoutTools.Single(parts.Belt, inlet.Step(Dir.East), Dir.West));
                site.Result.Entities.Add(LayoutTools.Single(parts.Belt, inlet.Step(Dir.East, 2), Dir.West));
                site.Result.Entities.Add(new LayoutEntity(parts.Splitter, split.X + 0.5, split.Y + 1, Dir.West * 4, new JsonObject { ["output_priority"] = "right" }));
                site.Net(spillKey(group.Key.Ware, group.Key.Stop), NetKind.BeltFan).Sources.Add(new Crossing(spill, Dir.West));
                inlet = split;
                entrance = new BeltGoal(split, 1 << Dir.West);
            }
            List<Trunk> pair = group.ToList();
            column = Math.Max(column, inlet.X + 2 + pair.Count);
            if(site.Feedback != null && site.Made.TryGetValue((group.Key.Ware.Name, 0), out Crossing rest)) {
                // Das Produkt kommt erst an der Anlage vorbei, die es braucht, und dann zur Station.
                if(pair.Count > 1 || group.Key.Stop > 0) return false;
                site.Net(keyOf(pair[0]), NetKind.BeltMerge).Goals.Add(site.Feedback.Value);
                Net pass = site.Net($"pass:{group.Key.Ware.Name}", NetKind.BeltFan);
                pass.Sources.Add(rest);
                pass.Goals.Add(entrance);
                continue;
            }
            if(pair.Count == 1) {
                site.Net(keyOf(pair[0]), NetKind.BeltMerge).Goals.Add(entrance);
                continue;
            }
            Tile at = inlet.Step(Dir.East);
            if(!meet(at, Dir.West)) return false;
            site.Net(keyOf(pair[1]), NetKind.BeltMerge).Goals.Add(new BeltGoal(at, 1 << Dir.South));
            site.Net(keyOf(pair[0]), NetKind.BeltMerge).Goals.Add(new BeltGoal(at, 1 << Dir.North));
        }

        Crossing origin(LayoutWare w, Trunk t) => w.Made ? site.Made[(w.Name, t.StopOf[w])] : new Crossing(terminal(w, t.StopOf[w]), Dir.East);
        foreach(Trunk t in flow.Trunks.Where(t => !t.Line.Output).OrderBy(t => origin(t.Line.Wares[0], t).At.Y).ToList()) {
            Net net = site.Net(keyOf(t), NetKind.BeltFan);
            Net feed(LayoutWare w) {
                Net f = site.Net($"feed:{w.Name}#{t.StopOf[w]}", NetKind.BeltFan);
                if(f.Sources.Count == 0) f.Sources.Add(origin(w, t));
                return f;
            }
            if(t.Line.Loop) {
                Ring ring = site.Rings.First(r => r.Trunk == t);
                net.Sources.Add(new Crossing(ring.Out, Dir.South));
                foreach((LayoutWare w, Crossing gate) in ring.Gates) feed(w).Goals.Add(BeltGoal.Into(gate.At, gate.Dir));
                // Der Rueckweg aus dem letzten Gang schliesst den Kreis.
                End last = t.Ends[^1];
                Net close = site.Net($"{keyOf(t)}~{t.Ends.Count}", NetKind.BeltFan);
                close.Sources.Add(backOf(last));
                close.Goals.Add(BeltGoal.Into(ring.In, Dir.South));
                continue;
            }
            if(t.Line.Wares.Count == 1) {
                feed(t.Line.Wares[0]).Goals.AddRange(net.Goals);
                net.Goals.Clear();
                continue;
            }
            // Zwei Waren laufen von links und rechts auf dasselbe Tile, so bekommt jede genau eine Spur.
            List<LayoutWare> wares = t.Line.Wares.OrderBy(w => origin(w, t).At.Y).ToList();
            Tile at = new Tile(column, origin(wares.FirstOrDefault(w => !w.Made) ?? wares[0], t).At.Y);
            column += 3;
            if(!meet(at, Dir.North)) return false;
            net.Sources.Add(new Crossing(at.Step(Dir.North), Dir.North));
            for(int i = 0; i < 2; i++) feed(wares[i]).Goals.Add(new BeltGoal(at, 1 << (i == 0 ? Dir.East : Dir.West)));
        }
        return true;
    }

    // --------------------------------------------------------------- Vor Ort hergestellt

    /// <summary>
    /// Stellt die Anlagen auf, die dem Hauptrezept zuarbeiten: moeglichst nah an dem, was sie brauchen und liefern,
    /// aber nicht in die Sammelstrasse und nicht vor die Stationen.
    /// </summary>
    private bool placePlants(Candidate c, Flow flow, Ground ground, Site site) {
        if(request.Plants == null) return true;
        Router router = site.Router;
        // Belts sollen zum untersten Gang, denn das Produkt faehrt ohnehin nach unten; Rohre zum naechstbesten.
        IEnumerable<Tile> beltOf(string item, int index) => flow.Trunks.Where(t => t.Line.Wares.Any(w => w.Name == item && (!w.Made || t.StopOf[w] == index))).SelectMany(t => t.Ends)
            .OrderByDescending(e => e.Y).Select(e => new Tile(e.Belt.End.X + e.Band.Edge, e.Y)).Take(1);
        foreach(LayoutWare w in main.Wares.Where(w => w.Made && !w.Fluid)) {
            site.Result.Shares[w.Name] = flow.Trunks.Where(t => t.StopOf.ContainsKey(w)).GroupBy(t => t.StopOf[w]).OrderBy(g => g.Key)
                .Select(g => g.Sum(t => t.Ends.Sum(x => x.Served)) * w.PerMachine).ToList();
        }
        foreach(PlantOrder order in request.Plants(c.Machines, site.Result.Shares)) {
            for(int n = 0; n < order.Count; n++) {
                Dictionary<string, int[,]?> near = new Dictionary<string, int[,]?>();
                foreach(PlantPipe p in order.Shapes[0].Pipes) {
                    IEnumerable<Tile> ports = site.Net("request:" + p.Fluid, NetKind.Pipe).Ports.Select(x => x[0].At);
                    near[p.Fluid] = LayoutTools.Distances(router, c.Spread ? ports : ports.TakeLast(1));
                }
                foreach(PlantBelt b in order.Shapes[0].Belts) near[b.Item] = LayoutTools.Distances(router, beltOf(b.Item, order.Index));
                (Plant Plant, Tile At)? spot = LayoutTools.FindSpot(router, order.Shapes, site.KeepFree, (plant, at) => {
                    int right = at.X + plant.Width, bottom = at.Y + plant.Height;
                    if(bottom > ground.TopLimit && right > leftOfStations && at.X <= rightOfStations) return null;
                    double cost = right >= c.From && at.X <= c.To && at.Y <= ground.TopLimit ? 25 : 0;
                    double far(string ware, Tile port, double weight) => near[ware] is int[,] d ? d[at.X + port.X, at.Y + port.Y] * weight : 0;
                    foreach(PlantPipe p in plant.Pipes) cost += far(p.Fluid, p.At[0].At, 1);
                    foreach(PlantBelt b in plant.Belts) cost += far(b.Item, b.In?.At ?? b.Out.At, 1.5);
                    return cost;
                });
                if(spot == null) return false;
                place(spot.Value.Plant, spot.Value.At, order, n, site);
            }
        }
        return true;
    }

    private static void place(Plant plant, Tile corner, PlantOrder order, int number, Site site) {
        Router router = site.Router;
        Tile move(Tile t) => new Tile(t.X + corner.X, t.Y + corner.Y);
        foreach(Tile t in plant.Tiles) router.Block(move(t));
        foreach(LayoutEntity e in plant.Entities) {
            MachineSlot? slot = e.Machine == null ? null : e.Machine with { Ware = order.Ware, Number = e.Machine.Number + number };
            site.Result.Entities.Add(e with { X = e.X + corner.X, Y = e.Y + corner.Y, Machine = slot });
        }
        site.Poles.Add(plant.Poles.Select(move).ToList());
        site.Unlit.AddRange(plant.Poles.Select(move));
        foreach(PlantPipe p in plant.Pipes) {
            Net net = site.Net("request:" + p.Fluid, NetKind.Pipe);
            List<Crossing> at = p.At.Select(a => new Crossing(move(a.At), a.Dir)).ToList();
            net.Ports.Add(at);
            foreach(Crossing a in at) router.OwnEdge(a.At, a.Dir, net.Id);
            site.KeepFree.Add(at[0].At);
        }
        foreach(Crossing a in plant.Closed) router.ForbidEdge(move(a.At), a.Dir);
        foreach(PlantBelt b in plant.Belts) {
            site.Made[(b.Item, order.Index)] = new Crossing(move(b.Out.At), b.Out.Dir);
            site.KeepFree.Add(move(b.Out.At));
            if(b.In == null) continue;
            site.Feedback = BeltGoal.Into(move(b.In.Value.At), b.In.Value.Dir);
            site.KeepFree.Add(move(b.In.Value.At.Step(Dir.Opposite(b.In.Value.Dir))));
        }
    }

    // --------------------------------------------------------------- Nebenprodukte

    /// <summary>Stellt die Verbrenner und Entlueftungen auf und haengt sie an die Netze ihrer Ware.</summary>
    private bool placeDrains(Candidate c, Flow flow, Site site) {
        foreach(LayoutWare w in main.Wares.Where(w => w.Drains.Count > 0)) {
            List<Trunk> trunks = flow.Trunks.Where(t => t.Line.Output && t.Line.Wares[0] == w).ToList();
            List<(Net Net, double Load)> feeds = w.Fluid
                ? new List<(Net, double)> { (site.Net(w.Key, NetKind.Pipe), w.PerMachine * c.Machines) }
                : trunks.GroupBy(t => w.Station ? t.StopOf[w] : t.Index).Select(g => (
                    w.Station ? site.Net(spillKey(w, g.Key), NetKind.BeltFan) : site.Net(keyOf(g.First()), NetKind.BeltMerge),
                    g.Sum(t => t.Ends.Sum(e => e.Served)) * w.PerMachine)).ToList();
            foreach((Net net, double load) in feeds) {
                List<DrainModule> modules = w.Drains.Where(d => d.PerSecond >= load).ToList();
                int number = 1;
                if(modules.Count == 0) {
                    if(!w.Fluid) return false;
                    modules.Add(w.Drains[^1]);
                    number = (int)Math.Ceiling(load / modules[0].PerSecond);
                }
                for(int n = 0; n < number; n++) {
                    Tile near = net.Sources.Count > 0 ? net.Sources[0].At : net.Ports.Count > 0 ? net.Ports[^1][0].At : new Tile(c.To, height / 2);
                    if(!placeModule(modules, w.Fluid, near, net, c, site)) return false;
                }
            }
        }
        return true;
    }

    private bool placeModule(List<DrainModule> modules, bool fluid, Tile near, Net net, Candidate c, Site site) {
        Router router = site.Router;
        DrainModule? module = null;
        Tile? corner = null;
        foreach(DrainModule m in modules) {
            corner = LayoutTools.FindSpot(router, module = m, near, site.KeepFree, c.From - 1, c.To);
            if(corner != null) break;
        }
        if(corner == null) return false;
        Tile at = corner.Value;
        int first = site.Result.Entities.Count;
        foreach(LayoutWire e in module!.Wires) site.Result.Wires.Add(new LayoutWire(first + e.A, e.PortA, first + e.B, e.PortB));
        for(int x = 0; x < module.Width; x++) for(int y = 0; y < module.Height; y++) router.Block(new Tile(at.X + x, at.Y + y));
        foreach(LayoutEntity e in module.Entities) {
            site.Result.Entities.Add(e with { X = e.X + at.X, Y = e.Y + at.Y });
            if(e.Name == parts.Pole) site.Poles.Add(new List<Tile> { new Tile(at.X + (int)Math.Floor(e.X), at.Y + (int)Math.Floor(e.Y)) });
        }
        Tile port = new Tile(at.X + module.Port.X, at.Y + module.Port.Y);
        if(fluid) {
            net.Ports.Add(new List<Crossing> { new Crossing(port, module.PortDir) });
            router.OwnEdge(port, module.PortDir, net.Id);
            site.KeepFree.Add(port);
        } else {
            net.Goals.Add(BeltGoal.Into(port, module.PortDir));
        }
        return true;
    }
}

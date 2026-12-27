namespace Fdash.Analysis.Blueprints.Layout;

/// <summary>Ein Belt entlang einer Maschinenreihe mit einer oder zwei Waren (dann je Spur eine).</summary>
internal sealed class BeltLine {
    public required List<LayoutWare> Wares { get; init; }
    public required bool Output { get; init; }
    /// <summary>0 = Seite A, 1 = Seite B der Reihe.</summary>
    public required int Side { get; init; }
    /// <summary>Zweiter Belt von der Maschine aus, nur mit langen Inserter erreichbar.</summary>
    public required bool Far { get; init; }
    /// <summary>
    /// Beliebig viele Zutaten gemischt auf einem Belt, der im Kreis faehrt. Jede wird nur nachgelegt, solange
    /// weniger als ihr Anteil unterwegs ist, damit keine die anderen verdraengt.
    /// </summary>
    public bool Loop { get; init; }
    /// <summary>
    /// Der Belt faehrt als eine einzige Schlange nacheinander durch alle Gaenge, statt sich zu verzweigen. So kommt
    /// auch eine Ware ueberall an, von der es anfangs fast nichts gibt.
    /// </summary>
    public bool Snake => !Output && (Loop || Wares.Any(w => w.Scarce));
    public double PerMachine => Wares.Sum(w => w.PerMachine);
    public string Name => string.Join("+", Wares.Select(w => w.Name));

    /// <summary>
    /// Auf welcher Spur eines <see cref="Loop"/> jede Ware faehrt: 0 links, 1 rechts. Beide sollen etwa gleich
    /// viel tragen.
    /// </summary>
    public IReadOnlyDictionary<LayoutWare, int> Lanes() {
        Dictionary<LayoutWare, int> lanes = new Dictionary<LayoutWare, int>();
        double[] load = new double[2];
        foreach(LayoutWare w in Wares.OrderByDescending(w => w.PerMachine)) {
            int lane = load[0] <= load[1] ? 0 : 1;
            lanes[w] = lane;
            load[lane] += w.PerMachine;
        }
        return lanes;
    }

    /// <summary>Was eine Maschine je Sekunde von der staerker belasteten Spur eines <see cref="Loop"/> nimmt.</summary>
    public double BusiestLane() => Lanes().GroupBy(l => l.Value).Max(g => g.Sum(l => l.Key.PerMachine));

    /// <summary>
    /// Was der Belt je Sekunde von jeder Ware traegt. Inserter legen nur auf die ferne Spur ab, ein Produkt
    /// bekommt also wie eine von zwei Zutaten bloss die Haelfte.
    /// </summary>
    public double Capacity(LayoutParts parts) => Output || Wares.Count > 1
        ? parts.BeltPerSecond / 2 * 0.95
        : Math.Min(parts.BeltPerSecond * 0.95, parts.StationPerSecond);
}

/// <summary>Welche feste Ware auf welchem der hoechstens vier Belts einer Reihe liegt.</summary>
internal sealed class LinePlan {
    public required List<BeltLine> Lines { get; init; }
    public required string Name { get; init; }

    public BeltLine? At(int side, bool far) => Lines.FirstOrDefault(l => l.Side == side && l.Far == far);

    /// <summary>Alle sinnvollen Aufteilungen. Leer, wenn die Waren nicht auf vier Belts passen.</summary>
    public static List<LinePlan> All(LayoutRequest request) {
        List<LayoutWare> solids = request.Wares.Where(w => !w.Fluid).ToList();
        List<LayoutWare> outputs = solids.Where(w => w.Output).ToList();
        List<LayoutWare> inputs = solids.Where(w => !w.Output).OrderByDescending(w => w.PerMachine).ToList();
        List<LinePlan> plans = new List<LinePlan>();
        int slots = 4 - outputs.Count;
        if(slots < 0) return plans;

        // Von "jeder Zutat ihr Belt" bis "so viele Paare wie moeglich".
        for(int lines = Math.Min(slots, inputs.Count); lines >= (inputs.Count + 1) / 2; lines--) {
            List<List<LayoutWare>> groups = pair(inputs, lines);
            for(int outputSide = 1; outputSide >= 0; outputSide--) {
                foreach(bool spread in new[] { false, true }) {
                    // Zwei Zutaten-Belts koennen statt nebeneinander auch beidseitig liegen.
                    if(spread && (groups.Count < 2 || outputs.Count > 1)) continue;
                    LinePlan? plan = assign(groups, outputs, outputSide, spread);
                    if(plan != null) plans.Add(plan);
                }
            }
            if(lines == 0) break;
        }
        return plans;
    }

    /// <summary>
    /// Aufteilungen fuer Gaenge, die sich zwei Reihen teilen: jede Verteilung der Belts auf die beiden Seiten, auch
    /// alle auf einer, damit die andere den Rohren bleibt.
    /// </summary>
    public static List<LinePlan> Shared(LayoutRequest request) {
        List<LayoutWare> solids = request.Wares.Where(w => !w.Fluid).ToList();
        List<LayoutWare> outputs = solids.Where(w => w.Output).ToList();
        List<LayoutWare> inputs = solids.Where(w => !w.Output).OrderByDescending(w => w.PerMachine).ToList();
        List<LinePlan> plans = new List<LinePlan>();
        for(int lines = Math.Min(4 - outputs.Count, inputs.Count); lines >= (inputs.Count + 1) / 2; lines--) {
            List<List<LayoutWare>> groups = outputs.Select(w => new List<LayoutWare> { w }).Concat(pair(inputs, lines)).ToList();
            for(int mask = 0; mask < 1 << groups.Count; mask++) {
                List<BeltLine> all = new List<BeltLine>();
                for(int side = 0; side < 2; side++) {
                    all.AddRange(Enumerable.Range(0, groups.Count).Where(i => (mask >> i & 1) == side)
                        .OrderByDescending(i => groups[i].Sum(w => w.PerMachine))
                        .Select((i, place) => new BeltLine { Wares = groups[i], Output = i < outputs.Count, Side = side, Far = place > 0 }));
                }
                if(all.GroupBy(l => l.Side).Any(g => g.Count() > (g.Any(l => l.Snake) ? 1 : 2))) continue;
                plans.Add(new LinePlan { Lines = all, Name = $"{lines}in{outputs.Count}out-{string.Concat(all.Select(l => l.Side))}" });
            }
            if(lines == 0) break;
        }
        return plans;
    }

    /// <summary>
    /// Aufteilungen mit einem Ring (<see cref="BeltLine.Loop"/>) fuer Rezepte mit vielen Zutaten. Er braucht eine Seite
    /// fuer sich; auf der anderen liegen die Produkte und, wenn noch Platz ist, die mengenstaerksten Zutaten.
    /// </summary>
    public static List<LinePlan> Loops(LayoutRequest request) {
        List<LayoutWare> solids = request.Wares.Where(w => !w.Fluid).ToList();
        List<LayoutWare> outputs = solids.Where(w => w.Output).ToList();
        List<LayoutWare> inputs = solids.Where(w => !w.Output).OrderByDescending(w => w.PerMachine).ToList();
        List<LinePlan> plans = new List<LinePlan>();
        if(outputs.Count > 2 || inputs.Count < 3) return plans;
        // Was neben dem Ring faehrt: Nummern der Zutaten je Belt.
        List<int[][]> beside = new List<int[][]> { Array.Empty<int[]>() };
        if(outputs.Count < 2) beside.AddRange(new[] { new[] { new[] { 0 } }, new[] { new[] { 0, 1 } } });
        if(outputs.Count == 0) beside.AddRange(new[] { new[] { new[] { 0 }, new[] { 1 } }, new[] { new[] { 0, 2 }, new[] { 1, 3 } } });
        foreach(int[][] own in beside) {
            int taken = own.Sum(o => o.Length);
            if(inputs.Count - taken < 3) continue;
            List<(List<LayoutWare> Wares, bool Output)> others = outputs.Select(w => (new List<LayoutWare> { w }, true))
                .Concat(own.Select(o => (o.Select(i => inputs[i]).ToList(), false))).OrderByDescending(o => o.Item1.Sum(w => w.PerMachine)).ToList();
            for(int side = 0; side < 2; side++) {
                List<BeltLine> all = others.Select((o, place) => new BeltLine { Wares = o.Wares, Output = o.Output, Side = 1 - side, Far = place > 0 }).ToList();
                all.Add(new BeltLine { Wares = inputs.Skip(taken).ToList(), Output = false, Side = side, Far = false, Loop = true });
                plans.Add(new LinePlan { Lines = all, Name = $"ring{inputs.Count - taken}+{taken}in{outputs.Count}out-{side}" });
            }
        }
        return plans;
    }

    private static LinePlan? assign(List<List<LayoutWare>> inputs, List<LayoutWare> outputs, int outputSide, bool spread) {
        List<(int Side, bool Far)> free = new List<(int, bool)>();
        int inputSide = 1 - outputSide;
        if(spread) {
            if(outputs.Count == 0) free.AddRange(new[] { (inputSide, false), (outputSide, false), (inputSide, true), (outputSide, true) });
            else free.AddRange(new[] { (inputSide, false), (outputSide, true), (inputSide, true) });
        } else {
            free.AddRange(new[] { (inputSide, false), (inputSide, true) });
            if(outputs.Count <= 1) free.Add((outputSide, true));
            if(outputs.Count == 0) free.Add((outputSide, false));
        }
        if(inputs.Count > free.Count) return null;

        List<BeltLine> lines = new List<BeltLine>();
        for(int i = 0; i < outputs.Count; i++) {
            (int side, bool far) = i < 2 ? (outputSide, i == 1) : (inputSide, i == 3 || inputs.Count > 0);
            lines.Add(new BeltLine { Wares = new List<LayoutWare> { outputs[i] }, Output = true, Side = side, Far = far });
        }
        // Mengenstarkes gehoert auf den nahen Belt, dort greifen auch schnelle Inserter.
        List<List<LayoutWare>> sorted = inputs.OrderByDescending(g => g.Sum(w => w.PerMachine)).ToList();
        for(int i = 0; i < sorted.Count; i++) {
            lines.Add(new BeltLine { Wares = sorted[i], Output = false, Side = free[i].Side, Far = free[i].Far });
        }
        if(lines.Select(l => (l.Side, l.Far)).Distinct().Count() != lines.Count) return null;
        return new LinePlan { Lines = lines, Name = $"out{(outputSide == 1 ? "B" : "A")}{(spread ? "-spread" : "")}-{inputs.Count}lines" };
    }

    /// <summary>Verteilt die Zutaten auf so viele Belts; zusammen kommen die mengenschwaechsten, stark mit schwach.</summary>
    private static List<List<LayoutWare>> pair(List<LayoutWare> inputs, int lines) {
        int pairs = inputs.Count - lines, single = inputs.Count - 2 * pairs;
        List<List<LayoutWare>> result = inputs.Take(single).Select(w => new List<LayoutWare> { w }).ToList();
        for(int i = 0; i < pairs; i++) result.Add(new List<LayoutWare> { inputs[single + i], inputs[inputs.Count - 1 - i] });
        return result;
    }
}

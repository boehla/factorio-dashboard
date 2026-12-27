using System.Text.Json.Nodes;

namespace Fdash.Analysis.Blueprints.Layout;

/// <summary>Was <see cref="BlockLayouter"/> und <see cref="DenseLayouter"/> gemeinsam brauchen: Plaetze suchen, Strom, Ausgabe.</summary>
internal static class LayoutTools {
    /// <summary>Der naechste freie Platz mit einem Tile Luft ringsum; zwischen laneFrom und laneTo laufen die Belts, dort moeglichst nicht.</summary>
    public static Tile? FindSpot(Router router, DrainModule module, Tile near, HashSet<Tile> keepFree, int laneFrom, int laneTo) {
        int[,] sum = occupied(router, keepFree);
        Tile? best = null;
        double bestCost = double.MaxValue;
        for(int x = 1; x + module.Width < router.Width; x++) {
            for(int y = 1; y + module.Height < router.Height; y++) {
                int x2 = x + module.Width + 1, y2 = y + module.Height + 1;
                if(sum[x2, y2] - sum[x - 1, y2] - sum[x2, y - 1] + sum[x - 1, y - 1] > 0) continue;
                double cost = Math.Abs(x + module.Port.X - near.X) + Math.Abs(y + module.Port.Y - near.Y);
                if(x2 > laneFrom && x < laneTo) cost += 25;
                if(cost >= bestCost) continue;
                bestCost = cost;
                best = new Tile(x, y);
            }
        }
        return best;
    }

    /// <summary>Der guenstigste freie Platz fuer eine Anlage mit einem Tile Luft ringsum.</summary>
    /// <param name="cost">Null, wo sie nicht stehen soll.</param>
    public static (Plant, Tile)? FindSpot(Router router, IReadOnlyList<Plant> shapes, HashSet<Tile> keepFree, Func<Plant, Tile, double?> cost) {
        int[,] sum = occupied(router, keepFree);
        (Plant, Tile)? best = null;
        double least = double.MaxValue;
        foreach(Plant p in shapes) {
            for(int x = 1; x + p.Width < router.Width; x++) {
                for(int y = 1; y + p.Height < router.Height; y++) {
                    int x2 = x + p.Width + 1, y2 = y + p.Height + 1;
                    if(sum[x2, y2] - sum[x - 1, y2] - sum[x2, y - 1] + sum[x - 1, y - 1] > 0) continue;
                    if(cost(p, new Tile(x, y)) is not double c || c >= least) continue;
                    least = c;
                    best = (p, new Tile(x, y));
                }
            }
        }
        return best;
    }

    /// <summary>Wie weit jedes Tile vom naechsten der genannten entfernt ist, Hindernisse nicht beachtet; null, wenn es keine gibt.</summary>
    public static int[,]? Distances(Router router, IEnumerable<Tile> from) {
        List<Tile> start = from.Where(router.Inside).ToList();
        if(start.Count == 0) return null;
        int w = router.Width, h = router.Height;
        int[,] d = new int[w, h];
        for(int x = 0; x < w; x++) for(int y = 0; y < h; y++) d[x, y] = w + h;
        foreach(Tile t in start) d[t.X, t.Y] = 0;
        for(int x = 0; x < w; x++) {
            for(int y = 0; y < h; y++) d[x, y] = Math.Min(d[x, y], Math.Min(x > 0 ? d[x - 1, y] + 1 : w + h, y > 0 ? d[x, y - 1] + 1 : w + h));
        }
        for(int x = w - 1; x >= 0; x--) {
            for(int y = h - 1; y >= 0; y--) d[x, y] = Math.Min(d[x, y], Math.Min(x < w - 1 ? d[x + 1, y] + 1 : w + h, y < h - 1 ? d[x, y + 1] + 1 : w + h));
        }
        return d;
    }

    /// <summary>Belegte Tiles links oberhalb jeder Stelle.</summary>
    private static int[,] occupied(Router router, HashSet<Tile> keepFree) {
        int[,] sum = new int[router.Width + 1, router.Height + 1];
        for(int x = 0; x < router.Width; x++) {
            for(int y = 0; y < router.Height; y++) {
                Tile t = new Tile(x, y);
                sum[x + 1, y + 1] = sum[x, y + 1] + sum[x + 1, y] - sum[x, y] + (router.IsBlocked(t) || keepFree.Contains(t) ? 1 : 0);
            }
        }
        return sum;
    }

    /// <summary>
    /// Waehlt so viele Masten, dass jeder Verbraucher versorgt ist: immer den, der am meisten Neues abdeckt.
    /// Am liebsten in der Inserter-Zeile oder zwischen zwei Maschinen, denn alles andere steht den Rohren im Weg.
    /// </summary>
    public static List<Tile>? PlacePoles(LayoutParts parts, Router router, List<(Tile From, Tile To)> consumers, HashSet<Tile> keepFree, HashSet<Tile> good) {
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
                if(poles.Count > 0 && poles.Any(p => Reach(p, t) <= parts.PoleReach)) score += 0.3;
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

    /// <summary>Je Mast das naechste freie Tile, das er noch versorgt, fuer eine Lampe; ist keines frei, bleibt sie weg.</summary>
    public static List<Tile> Lamps(LayoutParts parts, IEnumerable<Tile> poles, Func<Tile, bool> free) {
        int reach = parts.PoleCover;
        List<Tile> around = Enumerable.Range(-reach, 2 * reach + 1).SelectMany(x => Enumerable.Range(-reach, 2 * reach + 1).Select(y => new Tile(x, y)))
            .OrderBy(t => t.X * t.X + t.Y * t.Y).ToList();
        HashSet<Tile> lamps = new HashSet<Tile>();
        foreach(Tile pole in poles) {
            foreach(Tile o in around) {
                Tile t = new Tile(pole.X + o.X, pole.Y + o.Y);
                if(t == pole || !free(t) || !lamps.Add(t)) continue;
                break;
            }
        }
        return lamps.ToList();
    }

    public static double Reach(Tile a, Tile b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>
    /// Verbindet Gruppen von Masten mit dem Stromnetz und setzt dafuer moeglichst wenige Zwischenmasten auf freie
    /// Tiles. Innerhalb einer Gruppe haengt schon alles zusammen.
    /// </summary>
    /// <param name="free">Ob dort ein Zwischenmast stehen darf.</param>
    /// <param name="added">Bekommt die Zwischenmasten.</param>
    public static bool Join(LayoutParts parts, List<Tile> connected, List<List<Tile>> groups, Router router, Func<Tile, bool> free, List<Tile> added) {
        int r = (int)parts.PoleReach;
        List<Tile> steps = new List<Tile>();
        for(int dx = -r; dx <= r; dx++) {
            for(int dy = -r; dy <= r; dy++) if((dx, dy) != (0, 0) && Reach(default, new Tile(dx, dy)) <= parts.PoleReach) steps.Add(new Tile(dx, dy));
        }
        // Weite Spruenge zuerst, dann stehen die Zwischenmasten nicht dichter als noetig.
        steps = steps.OrderByDescending(s => Reach(default, s)).ToList();
        Dictionary<Tile, List<Tile>> open = new Dictionary<Tile, List<Tile>>();
        foreach(List<Tile> group in groups) foreach(Tile t in group) open[t] = group;
        List<Tile> grid = connected.ToList();
        while(open.Count > 0) {
            Dictionary<Tile, Tile?> from = new Dictionary<Tile, Tile?>();
            Queue<Tile> queue = new Queue<Tile>();
            foreach(Tile t in grid) {
                from[t] = null;
                queue.Enqueue(t);
            }
            List<Tile>? found = null;
            while(found == null && queue.TryDequeue(out Tile t)) {
                foreach(Tile s in steps) {
                    Tile n = new Tile(t.X + s.X, t.Y + s.Y);
                    if(open.TryGetValue(n, out found)) {
                        for(Tile? p = t; p != null && from[p.Value] != null; p = from[p.Value]) {
                            router.Block(p.Value);
                            added.Add(p.Value);
                            grid.Add(p.Value);
                        }
                        break;
                    }
                }
                if(found != null) break;
                foreach(Tile s in steps) {
                    Tile n = new Tile(t.X + s.X, t.Y + s.Y);
                    if(free(n) && from.TryAdd(n, t)) queue.Enqueue(n);
                }
            }
            if(found == null) return false;
            grid.AddRange(found);
            foreach(Tile t in found) open.Remove(t);
        }
        return true;
    }

    public static LayoutEntity Single(string name, Tile t, int dir, JsonObject? extra = null) =>
        new LayoutEntity(name, t.X + 0.5, t.Y + 0.5, dir * 4, extra);

    public static LayoutEntity Entity(LayoutParts parts, Piece p) {
        switch(p.Kind) {
            case PieceKind.Belt:
                return Single(parts.Belt, p.At, p.Dir);
            case PieceKind.BeltDown:
                return Single(parts.Underground, p.At, p.Dir, new JsonObject { ["type"] = "input" });
            case PieceKind.BeltUp:
                return Single(parts.Underground, p.At, p.Dir, new JsonObject { ["type"] = "output" });
            case PieceKind.Splitter:
                return new LayoutEntity(parts.Splitter, (p.At.X + p.Side.X) / 2.0 + 0.5, (p.At.Y + p.Side.Y) / 2.0 + 0.5, p.Dir * 4);
            case PieceKind.Pipe:
                return Single(parts.Pipe, p.At, 0);
            case PieceKind.PipeDown:
                return Single(parts.PipeToGround, p.At, p.Dir);
        }
        throw new InvalidOperationException(p.Kind.ToString());
    }
}

using System.Diagnostics;

namespace Fdash.Analysis.Blueprints;

/// <summary>
/// Sucht zu einem Rezept einen Block, der aufgeht. Zwei Anordner stehen zur Wahl: Der klassische baut Reihen, die
/// sich nach links verlaengern lassen, aber nur in einer Zelle; der dichte bringt mehr unter und kann auch groessere
/// Bloecke. Scheitern beide, hilft vielleicht ein anderes Gebaeude oder eine geringere Auslastung.
/// </summary>
internal sealed class BlockSearch {
    private static readonly TimeSpan classicLimit = TimeSpan.FromSeconds(12), searchLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan denseLimit = TimeSpan.FromSeconds(10), largeLimit = TimeSpan.FromSeconds(25);
    // Fuer jede Reihenaufteilung muss auch noch Platz fuer die Anlagen gefunden werden.
    private static readonly TimeSpan plantLimit = TimeSpan.FromSeconds(40);
    // Hier hilft vielleicht ein anderes Gebaeude: groesser, mit anderen Anschluessen oder ohne Brennstoff.
    private static readonly HashSet<string> buildingFailures = new HashSet<string> { "too_many_solids", "inserter_limit", "no_fuel", "heat", "special_pipes" };
    // Daran aendert eine kleinere Zahl an Maschinen etwas.
    private static readonly HashSet<string> sizeFailures = new HashSet<string> { "too_many_stations", "belt_limit", "fluid_limit", "no_space", "no_route", "timeout" };

    private readonly Func<int, string?, double, ProductionBlock> create;
    private readonly Func<ProductionBlock, TimeSpan, bool> solveClassic;
    private readonly Func<ProductionBlock, bool, TimeSpan, bool> solveDense;
    private readonly bool single;
    // Ob der klassische Anordner infrage kommt; einen Ring fuer viele Zutaten kennt nur der dichte.
    private bool classic;
    private readonly bool anyBuilding;
    private readonly Stopwatch clock = new Stopwatch();

    /// <param name="create">Neuer Versuch fuer Maschinenzahl, Gebaeude (null = Vorauswahl) und Auslastung.</param>
    /// <param name="solveDense">Der zweite Parameter verlangt so viele Maschinen wie moeglich.</param>
    /// <param name="single">Der Block ist eine einzelne Zelle.</param>
    /// <param name="building">Das ausdruecklich gewuenschte Gebaeude.</param>
    public BlockSearch(Func<int, string?, double, ProductionBlock> create, Func<ProductionBlock, TimeSpan, bool> solveClassic,
            Func<ProductionBlock, bool, TimeSpan, bool> solveDense, bool single, string? building) {
        this.create = (machines, other, load) => create(machines, other ?? building, load);
        this.solveClassic = solveClassic;
        this.solveDense = solveDense;
        this.single = single;
        classic = single;
        anyBuilding = building == null;
    }

    private TimeSpan patience(ProductionBlock block) => block.HasPlants ? plantLimit : single ? denseLimit : largeLimit;

    /// <summary>Genau so viele Maschinen; geht das nicht, nennt der Plan die groesste Zahl, die ginge.</summary>
    public ProductionBlock Exactly(int machines) {
        ProductionBlock first = create(machines, null, 1);
        if(first.DenseOnly) classic = false;
        if(classic ? solveClassic(first, classicLimit) : solveDense(first, false, patience(first))) return first;
        string building = first.Plan.Building, failure = first.Plan.Failure ?? "";
        if(classic && (sizeFailures.Contains(failure) || failure is "too_many_solids" or "inserter_limit")) {
            ProductionBlock dense = create(machines, building, 1);
            if(solveDense(dense, false, patience(dense))) return dense;
            if(failure == "too_many_solids") (first, failure, classic) = (dense, dense.Plan.Failure ?? "", false);
        }
        clock.Restart();
        ProductionBlock? better = otherBuilding(failure, b => {
            ProductionBlock other = create(machines, b, 1);
            return solve(other, false, searchLimit) ? other : null;
        });
        if(better != null) return better;

        bool crowded = isCrowded(building, failure);
        better = crowded ? slower(machines, building) : null;
        if(better != null) return better;
        if(crowded || sizeFailures.Contains(failure)) first.Plan.Fits = largest(building, machines, crowded)?.Plan.Machines;
        return first;
    }

    /// <summary>So viele Maschinen wie moeglich.</summary>
    /// <param name="ceiling">Mehr werden nicht versucht.</param>
    public ProductionBlock Most(int ceiling) {
        ProductionBlock first = create(1, null, 1);
        if(first.DenseOnly) classic = false;
        if(solveDense(first, true, patience(first)) && !single) return first;
        string building = first.Plan.Building, failure = first.Result != null ? "" : first.Plan.Failure ?? "";
        clock.Restart();
        if(classic && first.Result == null && !solveClassic(create(1, building, 1), searchLimit)) classic = false;
        bool crowded = first.Result == null && isCrowded(building, failure);
        ProductionBlock? best = largest(building, ceiling, crowded, first.Result != null ? first : null);
        return best ?? otherBuilding(failure, b => {
            ProductionBlock other = create(1, b, 1);
            return solveDense(other, true, searchLimit) ? other : null;
        }) ?? first;
    }

    private bool solve(ProductionBlock b, bool most, TimeSpan limit) => classic ? solveClassic(b, limit) : solveDense(b, most, limit);

    private ProductionBlock? otherBuilding(string failure, Func<string, ProductionBlock?> attempt) {
        if(!anyBuilding || !buildingFailures.Contains(failure)) return null;
        foreach(BuildingChoice b in create(1, null, 1).Plan.Buildings.Skip(1).Where(b => b.Buildable)) {
            if(clock.Elapsed > searchLimit) break;
            ProductionBlock? found = attempt(b.Name);
            if(found != null) return found;
        }
        return null;
    }

    // Fehlt an der Maschine Platz fuer Inserter oder ist schon eine einzige zu schnell fuer den Belt, hilft nur,
    // sie langsamer laufen zu lassen.
    private bool isCrowded(string building, string failure) =>
        failure == "inserter_limit" || failure == "belt_limit" && !solve(create(1, building, 1), false, searchLimit);

    private ProductionBlock? slower(int machines, string building, bool most = false) {
        TimeSpan limit = searchLimit;
        for(double load = 0.8; load > 0.15 && clock.Elapsed < limit; load *= 0.8) {
            ProductionBlock b = create(machines, building, load);
            if(b.HasPlants && !classic) limit = plantLimit;
            if(solve(b, most, limit - clock.Elapsed)) return b;
        }
        return null;
    }

    /// <summary>Die groesste Maschinenzahl unter <paramref name="ceiling"/>, die aufgeht.</summary>
    /// <param name="known">Dieses Ergebnis gibt es schon, gesucht ist nur ein besseres.</param>
    private ProductionBlock? largest(string building, int ceiling, bool crowded, ProductionBlock? known = null) {
        ProductionBlock? best = known;
        if(best == null) {
            ProductionBlock dense = create(1, building, 1);
            if(!crowded && solveDense(dense, true, single && !dense.HasPlants ? searchLimit : patience(dense))) best = dense;
            else if(crowded && !classic) return slower(1, building, true);
            if(best != null && best.Result!.Machines >= ceiling) return best;
        }
        if(!classic) return best;
        bool fits(int n) {
            if(clock.Elapsed > searchLimit) return false;
            ProductionBlock? b = crowded ? slower(n, building) : create(n, building, 1);
            if(b == null || !crowded && !solveClassic(b, searchLimit - clock.Elapsed)) return false;
            best = b;
            return true;
        }
        // Erst in groesser werdenden Schritten nach oben, dann den Bereich halbieren.
        int low = best?.Result!.Machines ?? 0, high = ceiling + 1;
        for(int step = 1; low + step < high; step *= 2) {
            if(fits(low + step)) low += step;
            else high = low + step;
        }
        while(high - low > 1) {
            int middle = (low + high) / 2;
            if(fits(middle)) low = middle;
            else high = middle;
        }
        // Mehr Maschinen teilen sich manchmal guenstiger auf Reihen auf als etwas weniger.
        for(int n = Math.Min(ceiling, low + 8); n > low + 1; n--) {
            if(fits(n)) low = n;
        }
        return best;
    }
}

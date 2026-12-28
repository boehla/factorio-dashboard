using System.Text.Json.Nodes;
using Fdash.Core;

namespace Fdash.Analysis.Blueprints.Layout;

/// <summary>Rohranschluss eines Gebaeudes: das Tile davor (relativ zur linken oberen Ecke) und die Richtung nach aussen.</summary>
/// <param name="Fluid">Null, wenn das Rezept diesen Anschluss nicht benutzt.</param>
/// <param name="Group">Anschluesse mit derselben Nummer haengen im Gebaeude zusammen, einer genuegt.</param>
/// <param name="Through">Laesst das Fluid in beide Richtungen durch, also auch weiter in eine Maschine, die direkt daneben steht.</param>
internal sealed record MachinePort(string? Fluid, bool Output, int X, int Y, int Dir, int Group, bool Through);

/// <summary>Ein Gebaeude in einer bestimmten Lage.</summary>
/// <param name="Direction">0 bis 3, siehe <see cref="Layout.Dir"/>.</param>
internal sealed record MachineView(int Width, int Height, int Direction, bool Mirror, IReadOnlyList<MachinePort> Ports) {
    /// <summary>
    /// Alle Lagen, in denen das Rezept seine Fluids an verschiedenen Stellen bekommt. Leer, wenn das Gebaeude das
    /// Rezept nicht annimmt oder ein Anschluss kein gewoehnliches Rohr vertraegt.
    /// </summary>
    /// <param name="energyFluid">Was in die Fluidbox der Energiequelle kommt, falls das Gebaeude eine hat.</param>
    public static List<MachineView> All(CrafterProto crafter, RecipeProto recipe, string? energyFluid = null) {
        List<MachineView> views = new List<MachineView>();
        foreach(bool mirror in crafter.Mirrorable ? new[] { false, true } : new[] { false }) {
            for(int turn = 0; turn < (crafter.Rotatable ? 4 : 1); turn++) {
                FluidPortPlan? plan = FluidPorts.For(crafter, recipe, turn * 4, mirror);
                if(plan == null) return views;
                (int width, int height) = FluidPorts.Size(crafter, turn * 4);
                List<MachinePort> ports = new List<MachinePort>();
                int group = 0;
                bool fits = true;
                void add(IEnumerable<FluidPort> list, string? fluid, bool output) {
                    foreach(FluidPort p in list) {
                        if(fluid != null && p.Categories.Count > 0 && !p.Categories.Contains("default")) fits = false;
                        ports.Add(new MachinePort(fluid, output, (int)Math.Floor(p.X + width / 2.0), (int)Math.Floor(p.Y + height / 2.0), p.Direction / 4, group, p.Flow == FluidBoxProto.Both));
                    }
                    group++;
                }
                foreach(FluidPortGroup g in plan.Inputs) add(g.Ports, g.Fluid, false);
                foreach(FluidPortGroup g in plan.Outputs) add(g.Ports, g.Fluid, true);
                foreach(FluidPortGroup g in plan.Energy) add(g.Ports, energyFluid, false);
                add(plan.Unused, null, false);
                if(!fits) return new List<MachineView>();
                MachineView view = new MachineView(width, height, turn, mirror, ports);
                if(!views.Any(v => v.sameAs(view))) views.Add(view);
            }
        }
        return views;
    }

    private bool sameAs(MachineView other) => Width == other.Width && Height == other.Height
        && Ports.Select(p => p with { Group = 0 }).ToHashSet().SetEquals(other.Ports.Select(p => p with { Group = 0 }));
}

/// <summary>Eine Ware, die der Block ueber eine Station oder einen Abfluss mit der Aussenwelt tauscht.</summary>
internal sealed class LayoutWare {
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required bool Output { get; init; }
    /// <summary>Menge je Sekunde fuer eine einzelne Maschine.</summary>
    public required double PerMachine { get; init; }
    /// <summary>
    /// False: Das Nebenprodukt wird im Block vernichtet und verlaesst ihn nie. Bei einem zugefuehrten Fluid
    /// bleibt das Rohr offen, weil es vor Ort entsteht.
    /// </summary>
    public bool Station { get; init; } = true;
    /// <summary>Eine <see cref="Plant"/> im Block stellt die Zutat her.</summary>
    public bool Made { get; init; }
    /// <summary>Entsteht aus dem Produkt, ist also anfangs knapp und muss sich erst vermehren.</summary>
    public bool Scarce { get; init; }
    /// <summary>
    /// Anlagen, die das Nebenprodukt vernichten, die kleinste zuerst. Mit Station bekommen sie nur, was der Zug
    /// nicht mehr abnimmt.
    /// </summary>
    public IReadOnlyList<DrainModule> Drains { get; init; } = new List<DrainModule>();
    public bool Fluid => Type == "fluid";
    public string Key => (Output ? "deliver:" : "request:") + Name;

    /// <summary>Dieselbe Ware, an deren Rohr diese Anlage haengt.</summary>
    public LayoutWare With(DrainModule module) => new LayoutWare {
        Name = Name, Type = Type, Output = Output, PerMachine = PerMachine, Station = Station, Made = Made, Scarce = Scarce, Drains = new List<DrainModule> { module }
    };
}

/// <summary>
/// Ein fertiges Stueck Blueprint, das eine Ware vernichtet: Verbrenner, Entlueftung oder Schluckloch. Die
/// Koordinaten sind relativ zur linken oberen Ecke.
/// </summary>
/// <param name="PerSecond">Was die Anlage schafft.</param>
/// <param name="Port">Belt: das erste Tile. Rohr: das Tile vor dem Anschluss.</param>
/// <param name="PortDir">Belt: Laufrichtung. Rohr: Richtung von der Anlage weg.</param>
internal sealed record DrainModule(string Name, int Width, int Height, double PerSecond, Tile Port, int PortDir,
    IReadOnlyList<LayoutEntity> Entities, IReadOnlyList<LayoutWire> Wires);

/// <summary>Ein Kabel zwischen zwei Teilen, die durch ihren Platz in der Liste benannt sind; Anschluesse wie im Blueprint.</summary>
internal readonly record struct LayoutWire(int A, int PortA, int B, int PortB);

internal sealed record InserterKind(string Name, double PerSecond);

/// <summary>Die Bauteile, die der Benutzer schon herstellen kann.</summary>
internal sealed class LayoutParts {
    public string Belt { get; init; } = "transport-belt";
    public string Underground { get; init; } = "underground-belt";
    public string Splitter { get; init; } = "splitter";
    public double BeltPerSecond { get; init; } = 15;
    public int BeltReach { get; init; } = 5;
    /// <summary>Was eine Item-Station laedt oder entlaedt: zwoelf einfache Inserter am Waggon.</summary>
    public double StationPerSecond { get; init; } = 14;
    public string Pipe { get; init; } = "pipe";
    public string PipeToGround { get; init; } = "pipe-to-ground";
    public int PipeReach { get; init; } = 10;
    public string Pole { get; init; } = "medium-electric-pole";
    public int PoleCover { get; init; } = 3;
    public double PoleReach { get; init; } = 9;
    public InserterKind Inserter { get; init; } = new InserterKind("inserter", 0.83);
    public InserterKind LongInserter { get; init; } = new InserterKind("long-handed-inserter", 1.2);
    /// <summary>Null, wenn noch nicht erforscht.</summary>
    public InserterKind? FastInserter { get; init; } = new InserterKind("fast-inserter", 2.31);
}

internal sealed class LayoutRequest {
    public required string Building { get; init; }
    /// <summary>Null bei Oefen: Sie suchen sich das Rezept nach der Zutat selbst.</summary>
    public required string? Recipe { get; init; }
    public required int Machines { get; init; }
    /// <summary>Das Gebaeude in allen brauchbaren Lagen.</summary>
    public required IReadOnlyList<MachineView> Views { get; init; }
    public required List<LayoutWare> Wares { get; init; }
    public LayoutParts Parts { get; init; } = new LayoutParts();
    /// <summary>Weitere Felder der Maschine im Blueprint, z. B. Module.</summary>
    public JsonObject? MachineExtra { get; init; }

    public LayoutRequest With(List<LayoutWare> wares) => new LayoutRequest {
        Building = Building, Recipe = Recipe, Machines = Machines, Views = Views, Wares = wares, Parts = Parts, MachineExtra = MachineExtra
    };
}

/// <summary>Auftrag fuer den <see cref="DenseLayouter"/>: ein Rezept in einem Block aus einer oder mehreren Zellen.</summary>
internal sealed class DenseRequest {
    /// <summary><see cref="LayoutRequest.Machines"/> gilt hier nicht.</summary>
    public required LayoutRequest Main { get; init; }
    /// <summary>Anlagen, die dem Hauptrezept auf so vielen Maschinen vor Ort zuarbeiten, dazu <see cref="LayoutResult.Shares"/>.</summary>
    public Func<int, IReadOnlyDictionary<string, List<double>>, List<PlantOrder>>? Plants { get; init; }
    /// <summary>Gewuenschte Maschinen, null = so viele wie moeglich.</summary>
    public int? Machines { get; init; }
    /// <summary>Mehr versorgen die Pumpen der Fluid-Stationen nicht.</summary>
    public int AtMost { get; init; } = int.MaxValue;
    public int CellsWide { get; init; } = 1;
    public int CellsHigh { get; init; } = 1;
}

/// <summary>Eine Haltestelle; braucht eine Ware mehr als eine, zaehlt <paramref name="Index"/> sie durch.</summary>
internal sealed record Stop(LayoutWare Ware, int Index);

/// <summary>Wo eine Ware den Stationsteil verlaesst oder betritt.</summary>
/// <param name="At">Belt-Abnahme und Rohr: erstes freies Tile. Belt-Lieferung: das Tile, in das der Belt laufen muss.</param>
internal sealed record Terminal(Stop Stop, Tile At);

/// <summary>Der freie Platz einer Zelle, nachdem die Stationen stehen.</summary>
internal sealed class Ground {
    /// <summary>True, wo nichts gebaut werden darf.</summary>
    public required bool[,] Taken { get; init; }
    /// <summary>Unterste freie Zeile oberhalb der obersten Station, ueber die ganze Breite nutzbar.</summary>
    public required int TopLimit { get; init; }
    public required IReadOnlyList<Terminal> Terminals { get; init; }
    public required IReadOnlyList<(double X, double Y)> Poles { get; init; }
}

/// <summary>Ein Teil des fertigen Blocks; die Position ist wie im Blueprint die Mitte.</summary>
/// <param name="Machine">Nur bei Maschinen, die ein Teilausbau weglassen kann.</param>
internal sealed record LayoutEntity(string Name, double X, double Y, int Direction, JsonObject? Extra = null, MachineSlot? Machine = null);

/// <summary>Welche Maschine das ist. Ein Teilausbau behaelt von jeder Ware die mit den kleinsten Nummern.</summary>
/// <param name="Ware">Null beim Hauptrezept, sonst die Ware, die sie im Block herstellt.</param>
/// <param name="Number">
/// Beim Hauptrezept zaehlt sie je Reihe von der Sammelstrasse weg: Manche Fluids laufen durch die Maschinen einer Reihe,
/// und bis zur letzten kommen sie nur, wenn alle davor stehen.
/// </param>
internal sealed record MachineSlot(string? Ware, int Number, int Width, int Height);

internal sealed class LayoutResult {
    public List<LayoutEntity> Entities { get; } = new List<LayoutEntity>();
    public List<LayoutWire> Wires { get; } = new List<LayoutWire>();
    /// <summary>
    /// Im Block hergestellte Items: was jede ihrer Anlagen je Sekunde liefern muss. Eine Anlage hat nur einen Belt,
    /// fuer mehr braucht es weitere.
    /// </summary>
    public Dictionary<string, List<double>> Shares { get; } = new Dictionary<string, List<double>>(StringComparer.Ordinal);
    /// <summary>Stehen im Blueprint ganz hinten, damit sie erst nach allem anderen gebaut werden.</summary>
    public List<Tile> Lamps { get; } = new List<Tile>();
    /// <summary>Reihen mal Maschinen je Reihe, fuer die Anzeige.</summary>
    public int Rows { get; init; }
    /// <summary>Belts, auf denen die Zutaten gemischt im Kreis fahren.</summary>
    public int Rings { get; init; }
    /// <summary>Maschinen des Hauptrezepts.</summary>
    public int Machines { get; init; }
    public string Variant { get; init; } = "";
    /// <summary>Haltestellen von oben nach unten, wie sie <see cref="BlockLayouter"/> angeschlossen hat.</summary>
    public IReadOnlyList<Stop> Stops { get; init; } = new List<Stop>();
}

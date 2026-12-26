using Fdash.Core;

namespace Fdash.Analysis;

/// <summary>
/// Zerlegt ein Ziel in das, was noch gebaut werden muss.
///
/// "Vorhanden" ist ein Item, wenn eine Zugstation es liefert oder es auf der
/// On-site-Liste steht. Laeuft es irgendwo in einer Maschine, aber ohne
/// Zugstation, ist es ein eigener Zustand: nicht offen, aber auch nicht fertig.
/// In allen drei Faellen endet die Kette dort.
///
/// Im Baum wird jedes Item nur einmal zerlegt; jede weitere Stelle ohne eigenes
/// Rezept ist ein Verweis auf die erste. Voll ausgeklappt haette ein
/// Pyanodons-Ziel weit ueber tausend Zeilen fuer gut hundert Items.
/// </summary>
public sealed class SupplyPlanner {
    /// <summary>Ab so vielen Maschinen ohne Zugstation wird ein Item als on-site vorgeschlagen.</summary>
    private const int onSiteSuggestionMachines = 10;

    // Kosten der Rezeptwahl. Die Groessenordnungen sind die Rangfolge: ein
    // vorhandenes Standardrezept schlaegt alles, danach zaehlt, wie viel neu
    // gebaut werden muss, und erst bei aehnlichem Aufwand der Rest.
    private const double skipStandardCost = 1e6;
    private const double byproductCost = 40;
    private const double researchCost = 20;
    private const double mineCost = 3;
    private const double burntCost = 50;

    /// <summary>Unter diesem Grundtempo ist ein Gebaeude mit Modulplaetzen ohne Module praktisch nutzlos.</summary>
    private const double slowWithoutModules = 0.5;

    private readonly SupplyWorld world;
    private readonly Dictionary<string, int> machineCache = new Dictionary<string, int>(StringComparer.Ordinal);

    public SupplyPlanner(SupplyWorld world) {
        this.world = world;
    }

    // ------------------------------------------------------------------ Vorrat

    /// <summary>train | onsite | running, oder null wenn das Item offen ist.</summary>
    public string? SupplyOf(string item) {
        if(world.Provides.ContainsKey(item)) return "train";
        if(world.OnSite.Contains(item)) return "onsite";
        return MachinesProducing(item) > 0 ? "running" : null;
    }

    /// <summary>Maschinen mit einem Rezept, das dieses Item herstellt, plus Bohrer.</summary>
    public int MachinesProducing(string item) {
        if(machineCache.TryGetValue(item, out int known)) return known;
        int sum = world.Mineable.TryGetValue(item, out int drills) ? drills : 0;
        foreach(RecipeProto r in world.Index.ProducedBy(item)) {
            if(!RecipeIndex.IsDisposal(r) && RecipeIndex.NetOutput(r, item) > 0) sum += world.MachinesOf(r.Name);
        }
        machineCache[item] = sum;
        return sum;
    }

    /// <summary>Zutaten eines Rezepts als leere Knoten.</summary>
    public static List<SupplyNode> NodesFrom(RecipeProto recipe) {
        List<SupplyNode> nodes = new List<SupplyNode>();
        foreach(RecipeIo i in recipe.Ingredients) {
            nodes.Add(new SupplyNode { ItemName = i.Name, ItemType = i.Type, AmountPerCraft = i.Amount });
        }
        return nodes;
    }

    // ---------------------------------------------------------------- Zerlegen

    /// <summary>
    /// Traegt fuer alle offenen Zutaten Rezepte ein, bis nur noch vorhandene
    /// Items uebrig sind. Fruehere Vorschlaege werden dabei verworfen, alles von
    /// Hand Gewaehlte bleibt — auch wenn es unter einem verworfenen Vorschlag lag.
    /// </summary>
    public BreakdownResult Breakdown(SupplyPlanChain chain) {
        BreakdownResult result = new BreakdownResult { RecipeName = chain.RecipeName };

        Dictionary<string, SupplyNode> byPath = new Dictionary<string, SupplyNode>(StringComparer.Ordinal);
        Dictionary<string, SupplyNode> byItem = new Dictionary<string, SupplyNode>(StringComparer.Ordinal);
        remember(chain.Nodes, "", byPath, byItem);
        clearAuto(chain.Nodes);

        Dictionary<string, string> picks = pickRecipes(chain.TargetItem, byItem.Keys);
        if(result.RecipeName.Length == 0 && picks.TryGetValue(chain.TargetItem, out string? own)) result.RecipeName = own;
        if(chain.Nodes.Count == 0 && world.Index.Recipes.TryGetValue(result.RecipeName, out RecipeProto? root)) {
            chain.Nodes.AddRange(NodesFrom(root));
        }

        HashSet<string> expanded = new HashSet<string>(StringComparer.Ordinal) { chain.TargetItem };
        collectExpanded(chain.Nodes, expanded);
        HashSet<string> unresolved = new HashSet<string>(StringComparer.Ordinal);
        fill(chain.Nodes, "", picks, byPath, byItem, expanded, unresolved, result);
        result.Unresolved = unresolved.OrderBy(x => x, StringComparer.Ordinal).ToList();
        return result;
    }

    /// <summary>Handarbeit einsammeln, bevor die Vorschlaege darueber verschwinden.</summary>
    private static void remember(List<SupplyNode> nodes, string path, Dictionary<string, SupplyNode> byPath,
            Dictionary<string, SupplyNode> byItem) {
        foreach(SupplyNode n in nodes) {
            string p = path + "/" + n.ItemName;
            if(n.Source == "ignore" || (n.ChildRecipe != null && n.Origin == SupplyOrigin.detached)) byPath.TryAdd(p, n);
            if(n.ChildRecipe != null && n.Origin == SupplyOrigin.manual) byItem.TryAdd(n.ItemName, n);
            remember(n.Children, p, byPath, byItem);
        }
    }

    private static void clearAuto(List<SupplyNode> nodes) {
        foreach(SupplyNode n in nodes) {
            if(n.Origin == SupplyOrigin.auto) {
                n.ChildRecipe = null;
                n.Origin = SupplyOrigin.manual;
                n.Children = new List<SupplyNode>();
            }
            clearAuto(n.Children);
        }
    }

    private static void collectExpanded(List<SupplyNode> nodes, HashSet<string> expanded) {
        foreach(SupplyNode n in nodes) {
            if(n.Source == "ignore") continue;
            if(n.ChildRecipe != null && n.Origin != SupplyOrigin.detached) expanded.Add(n.ItemName);
            collectExpanded(n.Children, expanded);
        }
    }

    private void fill(List<SupplyNode> nodes, string path, Dictionary<string, string> picks,
            Dictionary<string, SupplyNode> byPath, Dictionary<string, SupplyNode> byItem,
            HashSet<string> expanded, HashSet<string> unresolved, BreakdownResult result) {
        for(int i = 0; i < nodes.Count; i++) {
            SupplyNode n = nodes[i];
            string p = path + "/" + n.ItemName;

            if(n.ChildRecipe == null && byPath.TryGetValue(p, out SupplyNode? kept) && !ReferenceEquals(kept, n)) {
                n.Source = kept.Source;
                n.ChildRecipe = kept.ChildRecipe;
                n.Origin = kept.Origin;
                n.Children = kept.Children;
            }
            if(n.Source == "ignore" || SupplyOf(n.ItemName) != null) continue;

            if(n.ChildRecipe == null) {
                if(expanded.Contains(n.ItemName)) continue;   // Verweis auf die andere Stelle
                if(byItem.TryGetValue(n.ItemName, out SupplyNode? manual)) {
                    n.ChildRecipe = manual.ChildRecipe;
                    n.Children = manual.Children;
                } else if(picks.TryGetValue(n.ItemName, out string? recipe)
                        && world.Index.Recipes.TryGetValue(recipe, out RecipeProto? proto)) {
                    n.ChildRecipe = recipe;
                    n.Origin = SupplyOrigin.auto;
                    n.Children = NodesFrom(proto);
                    result.Planned++;
                } else {
                    unresolved.Add(n.ItemName);
                    continue;
                }
                expanded.Add(n.ItemName);
            }
            fill(n.Children, p, picks, byPath, byItem, expanded, unresolved, result);
        }
    }

    /// <summary>
    /// Waehlt je Item das Rezept. Reihenfolge: Standardrezept, sonst das mit dem
    /// wenigsten Neubau.
    ///
    /// Gerechnet wird als Fixpunkt ueber alle Rezepte: ein Item kostet eins plus
    /// seine Zutaten. Weil jede Stufe etwas kostet, sind die Zutaten der Wahl
    /// immer billiger als das Item selbst, und die Auswahl kann keinen Kreis
    /// enthalten — bei Pyanodons-Zuchtketten waere das sonst der Normalfall.
    /// </summary>
    private Dictionary<string, string> pickRecipes(string target, IEnumerable<string> alreadyPlanned) {
        Dictionary<string, double> cost = new Dictionary<string, double>(StringComparer.Ordinal);
        Dictionary<string, string> picks = new Dictionary<string, string>(StringComparer.Ordinal);
        HashSet<string> settled = new HashSet<string>(StringComparer.Ordinal);

        void settle(string item, double c) {
            if(item == target || !settled.Add(item)) return;
            cost[item] = c;
        }

        List<(string Item, RecipeProto Recipe, double Base)> options = new List<(string, RecipeProto, double)>();
        foreach(string item in alreadyPlanned) settle(item, 1);
        foreach(RecipeProto r in world.Index.Recipes.Values) {
            foreach(RecipeIo i in r.Ingredients) {
                if(SupplyOf(i.Name) != null) settle(i.Name, 0);
            }
        }
        foreach(string item in world.Mineable.Keys) settle(item, mineCost);
        foreach(string item in world.BurntFrom.Keys) settle(item, burntCost);

        foreach(string item in world.Index.Products) {
            if(settled.Contains(item)) continue;
            RecipeProto? standard = world.Index.StandardOf(item);
            bool preferStandard = standard != null && usable(standard);
            foreach(RecipeProto r in world.Index.ProducedBy(item)) {
                if(!usable(r) || RecipeIndex.NetOutput(r, item) <= 0) continue;
                double c = 1;
                if(preferStandard && r.Name != standard!.Name) c += skipStandardCost;
                if(!RecipeIndex.IsMainProduct(r, item)) c += byproductCost;
                if(world.Availability.TierOf(r) != RecipeTier.Available) c += researchCost;
                options.Add((item, r, c));
            }
        }

        bool changed = true;
        while(changed) {
            changed = false;
            foreach((string item, RecipeProto recipe, double b) in options) {
                double sum = b;
                foreach(RecipeIo i in recipe.Ingredients) {
                    sum += cost.TryGetValue(i.Name, out double ic) ? ic : double.PositiveInfinity;
                }
                if(double.IsPositiveInfinity(sum)) continue;
                if(cost.TryGetValue(item, out double old) && sum >= old - 1e-9) continue;
                cost[item] = sum;
                picks[item] = recipe.Name;
                changed = true;
            }
        }
        return picks;
    }

    private bool usable(RecipeProto r) {
        if(r.Hidden || RecipeIndex.IsDisposal(r)) return false;
        RecipeTier tier = world.Availability.TierOf(r);
        return tier == RecipeTier.Available || tier == RecipeTier.Researchable;
    }

    // ----------------------------------------------------------- Graph je Chain

    private sealed class Link {
        public required SupplyNode Node { get; init; }
        /// <summary>train | onsite | running | ignored | own | ref | leaf</summary>
        public required string Kind { get; init; }
        public Vertex? Target { get; init; }
        public double Amount { get; init; }
        public bool Cycle { get; set; }
    }

    private sealed class Vertex {
        public required string Item { get; init; }
        public required string Recipe { get; init; }
        public string Type { get; init; } = "item";
        public RecipeProto? Proto { get; init; }
        public List<SupplyNode> Nodes { get; init; } = new List<SupplyNode>();
        public List<Link> Links { get; } = new List<Link>();
        public double Demand { get; set; }
        public int Places { get; set; }
        public int Visit { get; set; }
        public bool Linked { get; set; }
    }

    private sealed class Graph {
        public required SupplyPlanChain Chain { get; init; }
        public required Vertex Root { get; init; }
        public Dictionary<SupplyNode, Vertex> ByNode { get; } = new Dictionary<SupplyNode, Vertex>();
        public Dictionary<string, Vertex> Main { get; } = new Dictionary<string, Vertex>(StringComparer.Ordinal);
        public Dictionary<Vertex, string> Path { get; } = new Dictionary<Vertex, string>();
        /// <summary>Von der Wurzel aus erreichbar, Zutaten vor ihren Verbrauchern.</summary>
        public List<Vertex> Order { get; } = new List<Vertex>();
    }

    private Graph build(SupplyPlanChain chain) {
        world.Index.Recipes.TryGetValue(chain.RecipeName, out RecipeProto? proto);
        Vertex root = new Vertex {
            Item = chain.TargetItem, Recipe = chain.RecipeName, Proto = proto, Nodes = chain.Nodes, Places = 1,
            Type = proto?.Products.FirstOrDefault(p => p.Name == chain.TargetItem)?.Type ?? "item"
        };
        Graph g = new Graph { Chain = chain, Root = root };
        g.Main[chain.TargetItem] = root;
        g.Path[root] = "";
        addVertices(g, chain.Nodes, "", true);
        // Zweiter Gang fuer Stellen, die gerade nicht zaehlen (Item inzwischen am
        // Zug, ignoriert): als Verweisziel nur, wenn es sonst keines gibt.
        addVertices(g, chain.Nodes, "", false);
        visit(g, root);
        return g;
    }

    private void addVertices(Graph g, List<SupplyNode> nodes, string path, bool activeOnly) {
        for(int i = 0; i < nodes.Count; i++) {
            SupplyNode n = nodes[i];
            if(activeOnly && (n.Source == "ignore" || SupplyOf(n.ItemName) != null)) continue;
            string p = path.Length == 0 ? i.ToString() : path + "." + i;
            if(n.ChildRecipe != null) {
                if(!g.ByNode.TryGetValue(n, out Vertex? v)) {
                    world.Index.Recipes.TryGetValue(n.ChildRecipe, out RecipeProto? proto);
                    v = new Vertex {
                        Item = n.ItemName, Type = n.ItemType, Recipe = n.ChildRecipe, Proto = proto, Nodes = n.Children
                    };
                    g.ByNode[n] = v;
                    g.Path[v] = p;
                }
                if(n.Origin != SupplyOrigin.detached) g.Main.TryAdd(n.ItemName, v);
            }
            addVertices(g, n.Children, p, activeOnly);
        }
    }

    private Link resolve(Graph g, SupplyNode n, RecipeProto? parent) {
        double amount = n.AmountPerCraft;
        if(parent != null) {
            // Kommt die Zutat hinten wieder heraus, wird nur die Differenz verbraucht.
            foreach(RecipeIo p in parent.Products) if(p.Name == n.ItemName) amount -= p.Amount;
            amount = Math.Max(0, amount);
        }
        if(n.Source == "ignore") return new Link { Node = n, Kind = "ignored", Amount = amount };
        string? supply = SupplyOf(n.ItemName);
        if(supply != null) return new Link { Node = n, Kind = supply, Amount = amount };
        if(g.ByNode.TryGetValue(n, out Vertex? own)) return new Link { Node = n, Kind = "own", Target = own, Amount = amount };
        if(g.Main.TryGetValue(n.ItemName, out Vertex? main)) return new Link { Node = n, Kind = "ref", Target = main, Amount = amount };
        return new Link { Node = n, Kind = "leaf", Amount = amount };
    }

    private void link(Graph g, Vertex v) {
        if(v.Linked) return;
        v.Linked = true;
        foreach(SupplyNode n in v.Nodes) v.Links.Add(resolve(g, n, v.Proto));
    }

    private void visit(Graph g, Vertex v) {
        v.Visit = 1;
        link(g, v);
        foreach(Link l in v.Links) {
            if(l.Target == null) continue;
            if(l.Target.Visit == 1) {
                l.Cycle = true;   // zurueck auf einen Vorfahren
                continue;
            }
            l.Target.Places++;
            if(l.Target.Visit == 0) visit(g, l.Target);
        }
        v.Visit = 2;
        g.Order.Add(v);
    }

    private static bool isOpen(Link l) => l.Kind == "own" || l.Kind == "ref" || l.Kind == "leaf";

    private List<string> missingOf(Vertex v) {
        List<string> missing = new List<string>();
        foreach(Link l in v.Links) {
            if(isOpen(l) && !l.Cycle && !missing.Contains(l.Node.ItemName)) missing.Add(l.Node.ItemName);
        }
        return missing;
    }

    private RecipeTier tierOf(Vertex v) => v.Proto == null ? RecipeTier.Locked : world.Availability.TierOf(v.Proto);

    private string statusOf(Vertex v) {
        if(tierOf(v) != RecipeTier.Available) return "research";
        return missingOf(v).Count > 0 ? "waiting" : "ready";
    }

    /// <summary>Verteilt die Zielrate der Chain ueber alle Stufen. Verweise zahlen auf
    /// die Stelle ein, auf die sie zeigen.</summary>
    private static void spread(Graph g) {
        if(g.Chain.TargetPerMin is not double target || target <= 0) return;
        g.Root.Demand = target;
        for(int i = g.Order.Count - 1; i >= 0; i--) {
            Vertex v = g.Order[i];
            double crafts = craftsPerMin(v);
            foreach(Link l in v.Links) {
                if(l.Target != null && !l.Cycle) l.Target.Demand += crafts * l.Amount;
            }
        }
    }

    private static double craftsPerMin(Vertex v) {
        if(v.Proto == null || v.Demand <= 0) return 0;
        double net = RecipeIndex.NetOutput(v.Proto, v.Item);
        return net > 0 ? v.Demand / net : 0;
    }

    // --------------------------------------------------------------- Baumansicht

    /// <summary>Haengt an jeden Knoten seinen aktuellen Zustand.</summary>
    public void Annotate(SupplyPlanChain chain) {
        Graph g = build(chain);
        spread(g);
        annotate(g, g.Root);
        foreach(Vertex v in g.ByNode.Values) annotate(g, v);
    }

    private void annotate(Graph g, Vertex v) {
        link(g, v);
        bool rated = g.Chain.TargetPerMin > 0 && v.Visit == 2;
        double crafts = craftsPerMin(v);
        foreach(Link l in v.Links) {
            SupplyNode n = l.Node;
            SupplyNodeState s = new SupplyNodeState {
                Status = l.Kind,
                Cycle = l.Cycle,
                Added = v.Proto != null && !v.Proto.Ingredients.Any(i => i.Name == n.ItemName),
                Machines = MachinesProducing(n.ItemName),
                Stations = world.Provides.TryGetValue(n.ItemName, out TrainWare? w) ? w.Stations : 0,
                RequiredPerMin = rated && l.Kind != "ignored" ? crafts * l.Amount : null
            };
            if(l.Target != null) {
                s.Tier = TierName(tierOf(l.Target));
                if(l.Kind == "ref") s.RefPath = g.Path[l.Target];
                else {
                    link(g, l.Target);
                    s.Status = statusOf(l.Target);
                    s.Missing = missingOf(l.Target);
                    if(s.Status == "research") s.Techs = world.Availability.MissingTechs(l.Target.Recipe);
                }
            } else if(l.Kind == "leaf") {
                (string reason, string? note) = leafReason(n.ItemName);
                s.Status = reason == "mine" ? "mine" : "open";
                s.Reason = reason;
                s.Note = note;
            }
            n.State = s;
        }
    }

    private (string Reason, string? Note) leafReason(string item) {
        if(world.Mineable.ContainsKey(item)) return ("mine", null);
        if(world.BurntFrom.TryGetValue(item, out string? fuel)) return ("burnt", fuel);
        bool any = false;
        foreach(RecipeProto r in world.Index.ProducedBy(item)) {
            if(RecipeIndex.IsDisposal(r) || r.Hidden || RecipeIndex.NetOutput(r, item) <= 0) continue;
            if(usable(r)) return ("unplanned", null);
            any = true;
        }
        return (any ? "unreachable" : "no_recipe", null);
    }

    public static string TierName(RecipeTier t) => t switch {
        RecipeTier.Available => "available",
        RecipeTier.Researchable => "researchable",
        RecipeTier.OutOfReach => "out_of_reach",
        _ => "locked"
    };

    // ----------------------------------------------------------------- Bauliste

    /// <summary>
    /// Was ueber alle uebergebenen Chains noch fehlt, jedes Item einmal. Mehrere
    /// Rezepte fuer dasselbe Item bleiben als Varianten nebeneinander stehen.
    /// </summary>
    public BuildListResult BuildList(IEnumerable<SupplyPlanChain> chains) {
        Dictionary<string, BuildEntry> entries = new Dictionary<string, BuildEntry>(StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> needs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        Dictionary<string, SupplyDemand> supplies = new Dictionary<string, SupplyDemand>(StringComparer.Ordinal);
        List<ChainSummary> summaries = new List<ChainSummary>();

        foreach(SupplyPlanChain chain in chains) {
            ChainSummary summary = new ChainSummary { Id = chain.Id };
            summaries.Add(summary);
            if(chain.TargetItem.Length == 0) continue;
            string? done = SupplyOf(chain.TargetItem);
            if(done != null) {
                summary.Status = done;
                demandFor(supplies, chain.TargetItem, "item", done, chain, chain.TargetPerMin);
                continue;
            }
            Graph g = build(chain);
            spread(g);
            bool rated = chain.TargetPerMin > 0;
            foreach(Vertex v in g.Order) {
                BuildEntry e = entryFor(entries, needs, v.Item, v.Type, chain.Id);
                addVariant(e, v, chain.Id, rated);
                double crafts = craftsPerMin(v);
                foreach(Link l in v.Links) {
                    string item = l.Node.ItemName;
                    double? required = rated ? crafts * l.Amount : null;
                    if(isOpen(l)) {
                        if(!l.Cycle) needs[v.Item].Add(item);
                        if(l.Kind != "leaf") continue;
                        BuildEntry leaf = entryFor(entries, needs, item, l.Node.ItemType, chain.Id);
                        if(required != null) leaf.RequiredPerMin = (leaf.RequiredPerMin ?? 0) + required;
                    } else if(l.Kind != "ignored") {
                        demandFor(supplies, item, l.Node.ItemType, l.Kind, chain, required);
                    }
                }
            }
        }

        foreach(BuildEntry e in entries.Values) finish(e);
        rank(entries, needs);
        foreach(ChainSummary s in summaries) {
            foreach(BuildEntry e in entries.Values) {
                if(!e.Chains.Contains(s.Id)) continue;
                switch(e.Section) {
                    case "ready": s.Ready++; break;
                    case "waiting": s.Waiting++; break;
                    case "research": s.Research++; break;
                    case "open": s.Open++; break;
                }
            }
        }

        return new BuildListResult {
            Entries = entries.Values.OrderBy(e => e.Level).ThenByDescending(e => e.Unlocks)
                .ThenBy(e => e.Item, StringComparer.Ordinal).ToList(),
            Supplies = supplies.Values.OrderBy(s => s.Item, StringComparer.Ordinal).ToList(),
            Requested = requested(entries, supplies),
            Chains = summaries,
            OnSite = world.OnSite.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            Suggestions = suggestions(),
            ExactAvailability = world.Availability.Exact
        };
    }

    private BuildEntry entryFor(Dictionary<string, BuildEntry> entries, Dictionary<string, HashSet<string>> needs,
            string item, string type, int chainId) {
        if(!entries.TryGetValue(item, out BuildEntry? e)) {
            e = new BuildEntry {
                Item = item, Type = type, Later = world.Later.Contains(item),
                RequestStations = world.Requests.TryGetValue(item, out TrainWare? w) ? w.Stations : 0
            };
            entries[item] = e;
            needs[item] = new HashSet<string>(StringComparer.Ordinal);
        }
        if(!e.Chains.Contains(chainId)) e.Chains.Add(chainId);
        return e;
    }

    private void addVariant(BuildEntry e, Vertex v, int chainId, bool rated) {
        BuildVariant? x = e.Variants.FirstOrDefault(o => o.Recipe == v.Recipe);
        if(x == null) {
            x = new BuildVariant {
                Recipe = v.Recipe,
                Tier = TierName(tierOf(v)),
                Standard = world.Index.StandardOf(v.Item)?.Name == v.Recipe,
                Ingredients = v.Proto?.Ingredients ?? new List<RecipeIo>()
            };
            if(tierOf(v) != RecipeTier.Available) x.Techs = world.Availability.MissingTechs(v.Recipe);
            e.Variants.Add(x);
        }
        x.Places += v.Places;
        if(!x.Chains.Contains(chainId)) x.Chains.Add(chainId);
        foreach(string m in missingOf(v)) if(!x.Missing.Contains(m)) x.Missing.Add(m);
        foreach(Link l in v.Links) {
            string item = l.Node.ItemName;
            if(l.Cycle && !x.Cycle.Contains(item)) x.Cycle.Add(item);
            if(l.Kind == "running" && !x.LocalOnly.Contains(item)) x.LocalOnly.Add(item);
        }
        if(!rated) return;
        x.RequiredPerMin = (x.RequiredPerMin ?? 0) + v.Demand;
        e.RequiredPerMin = (e.RequiredPerMin ?? 0) + v.Demand;
    }

    private void finish(BuildEntry e) {
        if(e.Variants.Count == 0) {
            (string reason, string? note) = leafReason(e.Item);
            e.Reason = reason;
            e.Note = note;
            // Ein Erzfeld erschliessen kann man sofort, dafuer braucht es kein Rezept.
            e.Section = reason == "mine" ? "ready" : "open";
            return;
        }
        foreach(BuildVariant v in e.Variants) {
            v.Status = v.Tier != "available" ? "research" : v.Missing.Count > 0 ? "waiting" : "ready";
            if(v.RequiredPerMin is double rate && world.Index.Recipes.TryGetValue(v.Recipe, out RecipeProto? r)) {
                v.Machines = Estimate(r, e.Item, rate);
            }
        }
        // Mehrere Rezepte eingeplant: es zaehlt das, mit dem man anfangen kann.
        if(e.Variants.Any(v => v.Status == "ready")) e.Section = "ready";
        else if(e.Variants.Any(v => v.Status == "waiting")) e.Section = "waiting";
        else e.Section = "research";
    }

    private static void rank(Dictionary<string, BuildEntry> entries, Dictionary<string, HashSet<string>> needs) {
        Dictionary<string, List<string>> usedBy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach(string item in entries.Keys) usedBy[item] = new List<string>();
        foreach(KeyValuePair<string, HashSet<string>> kv in needs) {
            foreach(string child in kv.Value) if(usedBy.ContainsKey(child)) usedBy[child].Add(kv.Key);
        }

        HashSet<string> visiting = new HashSet<string>(StringComparer.Ordinal);
        int levelOf(string item) {
            BuildEntry e = entries[item];
            if(e.Level > 0 || !visiting.Add(item)) return e.Level;
            int max = 0;
            foreach(string child in needs[item]) if(entries.ContainsKey(child)) max = Math.Max(max, levelOf(child));
            visiting.Remove(item);
            e.Level = max + 1;
            return e.Level;
        }

        foreach(string item in entries.Keys) {
            levelOf(item);
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal) { item };
            Queue<string> queue = new Queue<string>();
            queue.Enqueue(item);
            while(queue.Count > 0) {
                foreach(string parent in usedBy[queue.Dequeue()]) if(seen.Add(parent)) queue.Enqueue(parent);
            }
            entries[item].Unlocks = seen.Count - 1;
        }
    }

    private void demandFor(Dictionary<string, SupplyDemand> supplies, string item, string type, string supply,
            SupplyPlanChain chain, double? required) {
        if(!supplies.TryGetValue(item, out SupplyDemand? d)) {
            ItemState state = world.State(item);
            int machines = MachinesProducing(item);
            d = new SupplyDemand {
                Item = item, Type = type, Supply = supply, Machines = machines,
                Stations = world.Provides.TryGetValue(item, out TrainWare? w) ? w.Stations : 0,
                RequestStations = world.Requests.TryGetValue(item, out TrainWare? q) ? q.Stations : 0,
                ProducedPerMin = state.ProducedPerMin, ConsumedPerMin = state.ConsumedPerMin,
                NoSource = supply == "train" && machines == 0 && state.ProducedPerMin <= 0
            };
            supplies[item] = d;
        }
        if(!d.Chains.Contains(chain.Id)) d.Chains.Add(chain.Id);
        if(required is double r && r > 0) d.RequiredPerMin = (d.RequiredPerMin ?? 0) + r;
    }

    /// <summary>Was eine Zugstation anfordert, ohne dass eine andere es liefert.</summary>
    private List<RequestedItem> requested(Dictionary<string, BuildEntry> entries, Dictionary<string, SupplyDemand> supplies) {
        List<RequestedItem> list = new List<RequestedItem>();
        foreach(KeyValuePair<string, TrainWare> kv in world.Requests) {
            // Virtuelle Signale und Rezepte im Stationsnamen sind keine Ware.
            if(kv.Value.Type != "item" && kv.Value.Type != "fluid") continue;
            if(world.Provides.ContainsKey(kv.Key) || world.OnSite.Contains(kv.Key)) continue;
            list.Add(new RequestedItem {
                Item = kv.Key, Type = kv.Value.Type, Stations = kv.Value.Stations,
                Machines = MachinesProducing(kv.Key), Later = world.Later.Contains(kv.Key),
                Planned = entries.ContainsKey(kv.Key) || supplies.ContainsKey(kv.Key)
            });
        }
        list.Sort((a, b) => {
            int c = b.Stations.CompareTo(a.Stations);
            return c != 0 ? c : string.CompareOrdinal(a.Item, b.Item);
        });
        return list;
    }

    /// <summary>
    /// Kandidaten fuer die On-site-Liste: viele Maschinen, keine Zugstation, und
    /// ein laufendes Rezept braucht es. Letzteres haelt Bauteile fuers Lager draussen.
    /// </summary>
    private List<OnSiteSuggestion> suggestions() {
        HashSet<string> used = new HashSet<string>(StringComparer.Ordinal);
        foreach(RecipeProto r in world.Index.Recipes.Values) {
            if(world.MachinesOf(r.Name) <= 0 || RecipeIndex.IsDisposal(r)) continue;
            foreach(RecipeIo i in r.Ingredients) used.Add(i.Name);
        }
        List<OnSiteSuggestion> list = new List<OnSiteSuggestion>();
        foreach(string item in used) {
            if(world.OnSite.Contains(item) || world.Dismissed.Contains(item)) continue;
            if(world.Provides.ContainsKey(item) || world.Requests.ContainsKey(item)) continue;
            int machines = world.State(item).Machines;
            if(machines >= onSiteSuggestionMachines) list.Add(new OnSiteSuggestion(item, machines));
        }
        list.Sort((a, b) => {
            int c = b.Machines.CompareTo(a.Machines);
            return c != 0 ? c : string.CompareOrdinal(a.Item, b.Item);
        });
        return list;
    }

    // ------------------------------------------------------------------- Mengen

    /// <summary>
    /// Maschinen fuer eine Rate. Laeuft das Rezept schon, zaehlt das gemessene
    /// Tempo; sonst das Grundtempo des kleinsten Gebaeudes, das wir bauen koennen.
    /// </summary>
    public MachineEstimate? Estimate(RecipeProto recipe, string item, double perMin) {
        double net = RecipeIndex.NetOutput(recipe, item);
        if(net <= 0) return null;
        double seconds = perMin / net * recipe.EnergyRequired / 60;

        ItemState state = world.State(item);
        if(world.MachinesOf(recipe.Name) > 0 && state.AvgSpeed > 0) {
            return new MachineEstimate { Count = seconds / state.AvgSpeed, Measured = true };
        }

        CrafterProto? best = null;
        bool bestBuildable = false;
        foreach(CrafterProto c in world.Crafters) {
            if(c.Item == null || c.Speed <= 0 || !c.Categories.Any(recipe.Categories.Contains)) continue;
            bool buildable = canBuild(c.Item);
            if(best != null && bestBuildable && !buildable) continue;
            if(best != null && bestBuildable == buildable && c.Speed >= best.Speed) continue;
            best = c;
            bestBuildable = buildable;
        }
        if(best == null) return null;
        return new MachineEstimate {
            Building = best.Name,
            Count = seconds / best.Speed,
            NeedsModules = best.ModuleSlots > 0 && best.Speed < slowWithoutModules
        };
    }

    private bool canBuild(string item) {
        foreach(RecipeProto r in world.Index.ProducedBy(item)) {
            if(!RecipeIndex.IsDisposal(r) && world.Availability.TierOf(r) == RecipeTier.Available) return true;
        }
        return false;
    }
}

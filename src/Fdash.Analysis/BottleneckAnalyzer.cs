using System.Text.Json;
using Fdash.Collector;
using Fdash.Core;

namespace Fdash.Analysis;

/// <summary>
/// Sucht die Ursachen hinter dem, worauf in der Fabrik wirklich gewartet wird.
///
/// Ausgangspunkt sind nie Maschinen oder Tanks, sondern drei Arten von Bedarf:
/// ein leerer Zug ohne freie Beladestation, eine Requester-Kiste, deren Netz die
/// Ware nicht hat, und Labore ohne Paket. Eine stehende Maschine oder ein voller
/// Tank ist auf einer satten Basis der Normalfall und fuer sich keine Meldung.
///
/// Von jeder wartenden Ware geht es ueber die Hersteller nach unten, bis eine
/// Stufe nicht mehr an einer knappen Zutat haengt. Gemeldet wird nur diese.
/// </summary>
public sealed class BottleneckAnalyzer {
    /// <summary>Ueber so viel Spielzeit wird gemittelt.</summary>
    private const long windowTicks = 15 * 3600;
    /// <summary>Kuerzere Fenster sagen ueber products_finished noch nichts.</summary>
    private const long minWindowTicks = 3600;
    /// <summary>Kuerzer wartende Zuege sind normaler Betrieb.</summary>
    private const long minWaitTicks = 2 * 3600;
    /// <summary>So lange muss eine Kiste unversorgt sein.</summary>
    private const long minChestTicks = 3 * 3600;
    /// <summary>Ab dieser Auslastung laeuft eine Stufe am Anschlag.</summary>
    private const double saturated = 0.88;
    private const double siteRadius = 200;
    private const double stationRadius = 110;
    private const int maxDepth = 25;

    private readonly SnapshotView view;
    private readonly PrototypeExporter proto;
    private readonly Dictionary<string, State> states = new Dictionary<string, State>(StringComparer.Ordinal);

    public BottleneckAnalyzer(SnapshotView view, PrototypeExporter proto) {
        this.view = view;
        this.proto = proto;
    }

    /// <summary>Was zwischen zwei Durchlaeufen gemerkt wird, je Oberflaeche.</summary>
    private sealed class State {
        public string SaveId = "";
        public readonly List<(long Tick, List<SiteSample> Sites)> Samples = new List<(long, List<SiteSample>)>();
        public readonly List<(long Tick, long Wall)> Clock = new List<(long, long)>();
        /// <summary>Ware -&gt; Tick, seit dem sie in Kisten durchgehend fehlt.</summary>
        public readonly Dictionary<string, long> ChestSince = new Dictionary<string, long>(StringComparer.Ordinal);
        public long FirstTick = -1;
    }

    private sealed record Stop(string Name, string Item, bool Provides, MapPos Position, double Limit, double Trains);

    private sealed class Demand {
        public string Item = "";
        public string? Station;
        public int Trains;
        public int Chests;
        public bool Research;
        public long WaitTicks;
    }

    /// <summary>Alles, was ein Durchlauf liest, fertig aufbereitet.</summary>
    private sealed class World {
        public List<SiteStats> Sites = new List<SiteStats>();
        public Dictionary<string, List<SiteStats>> ByProduct = new Dictionary<string, List<SiteStats>>(StringComparer.Ordinal);
        public List<Stop> Stops = new List<Stop>();
        public HashSet<string> UndeliveredItems = new HashSet<string>(StringComparer.Ordinal);
        public Dictionary<string, (double P, double C)> Flows = new Dictionary<string, (double, double)>(StringComparer.Ordinal);
    }

    private sealed class Root {
        public string Item = "";
        public string Kind = "";
        public string Reason = "";
        public string Action = "";
        public List<SiteStats> Producers = new List<SiteStats>();
        public double? Utilization;
        public MapPos? Position;
        public List<BottleneckStep> Chain = new List<BottleneckStep>();
    }

    public BottleneckReport Analyze(string surface) {
        State state = stateFor(surface);
        JobPayload? sites = view.Get("sites", surface);
        JobPayload? assemblers = view.Get("assemblers", surface);
        JobPayload? trains = view.Get("trains");
        JobPayload? meta = view.Get("meta");
        long tick = meta == null ? 0 : (long)Json.Num(meta.Data, "tick");
        bool paused = updateClock(state, tick);

        if(sites != null) addSample(state, (long)Json.Num(sites.Data, "tick"), SiteSample.Read(sites.Data));
        else if(assemblers != null) {
            state.Samples.Clear();
            state.Samples.Add((tick, SiteSample.ReadLegacy(assemblers.Data)));
        }

        World world = buildWorld(state, surface);
        List<Demand> demands = new List<Demand>();
        bool detailed = trains != null && Json.Sub(trains.Data, "waiting").ValueKind != JsonValueKind.Undefined;
        int waitingTrains = detailed
            ? trainDemands(trains!.Data, surface, demands)
            : legacyTrainDemands(surface, demands);
        List<UndeliveredItem> undelivered = chestDemands(state, surface, tick, world, demands);
        labDemands(surface, sites, demands);

        List<Bottleneck> roots = collect(demands, world, out Dictionary<string, Root> chestRoots);
        return new BottleneckReport {
            Surface = surface,
            Detailed = detailed && sites != null,
            Paused = paused,
            WindowMinutes = (int)((state.Samples.Count > 1 ? state.Samples[^1].Tick - state.Samples[0].Tick : 0) / 3600),
            WaitingTrains = waitingTrains,
            Roots = roots,
            Undelivered = undelivered.ConvertAll(u => chestRoots.TryGetValue(u.Item, out Root? r)
                ? u with { Root = r.Item, RootKind = r.Kind } : u),
            MixedTrains = trains == null ? new List<MixedTrain>() : mixedTrains(trains.Data, surface)
        };
    }

    // ---------------------------------------------------------------- Zustand

    private State stateFor(string surface) {
        string save = view.SaveId;
        if(!states.TryGetValue(surface, out State? s) || s.SaveId != save) {
            s = new State { SaveId = save };
            states[surface] = s;
        }
        return s;
    }

    private static void addSample(State state, long tick, List<SiteSample> sites) {
        List<(long Tick, List<SiteSample> Sites)> list = state.Samples;
        // Ein aelterer Spielstand desselben Saves wurde geladen: alles Gemessene gilt nicht mehr.
        if(list.Count > 0 && tick < list[^1].Tick) list.Clear();
        if(list.Count > 0 && tick == list[^1].Tick) return;
        list.Add((tick, sites));
        while(list.Count > 2 && tick - list[1].Tick >= windowTicks) list.RemoveAt(0);
    }

    /// <summary>Ob das Spiel (fast) steht. Die Abfragen selbst lassen einen pausierten Server ein paar Ticks laufen.</summary>
    private bool updateClock(State state, long tick) {
        long now = view.Now();
        List<(long Tick, long Wall)> clock = state.Clock;
        if(clock.Count > 0 && tick < clock[^1].Tick) {
            clock.Clear();
            state.ChestSince.Clear();
            state.FirstTick = -1;
        }
        if(state.FirstTick < 0) state.FirstTick = tick;
        clock.Add((tick, now));
        while(clock.Count > 2 && now - clock[1].Wall >= 60) clock.RemoveAt(0);
        long seconds = now - clock[0].Wall;
        return seconds >= 20 && (tick - clock[0].Tick) / (double)seconds < 6;
    }

    // ------------------------------------------------------------- Aufbereiten

    private World buildWorld(State state, string surface) {
        World world = new World();
        if(state.Samples.Count > 0) {
            Dictionary<string, List<SiteSample>> history = new Dictionary<string, List<SiteSample>>(StringComparer.Ordinal);
            foreach((long _, List<SiteSample> sites) in state.Samples) {
                foreach(SiteSample s in sites) {
                    if(!history.TryGetValue(s.Key, out List<SiteSample>? h)) history[s.Key] = h = new List<SiteSample>();
                    h.Add(s);
                }
            }
            Dictionary<string, SiteSample> first = new Dictionary<string, SiteSample>(StringComparer.Ordinal);
            foreach(SiteSample s in state.Samples[0].Sites) first[s.Key] = s;
            long dt = state.Samples[^1].Tick - state.Samples[0].Tick;

            foreach(SiteSample s in state.Samples[^1].Sites) {
                first.TryGetValue(s.Key, out SiteSample? old);
                SiteStats stats = summarize(s, history[s.Key], old, dt);
                world.Sites.Add(stats);
                foreach(string p in stats.Products) {
                    if(!world.ByProduct.TryGetValue(p, out List<SiteStats>? l)) world.ByProduct[p] = l = new List<SiteStats>();
                    l.Add(stats);
                }
            }
        }

        JobPayload? stations = view.Get("stations", surface);
        if(stations != null) {
            foreach(JsonProperty st in Json.Object(stations.Data, "stations")) {
                StationLabel label = StationNames.Parse(st.Name);
                if(label.Item == null || !label.HasRole) continue;
                foreach(JsonElement at in Json.Array(st.Value, "at")) {
                    if(at.ValueKind != JsonValueKind.Array || at.GetArrayLength() < 4) continue;
                    world.Stops.Add(new Stop(st.Name, label.Item, label.Provides,
                        new MapPos((int)at[0].GetDouble(), (int)at[1].GetDouble()), at[2].GetDouble(), at[3].GetDouble()));
                }
            }
        }

        JobPayload? production = view.Get("production", surface);
        if(production != null) {
            foreach(JsonElement it in Json.Array(production.Data, "items")) {
                world.Flows[Json.Str(it, "item")] = (Json.Num(it, "produced_per_min"), Json.Num(it, "consumed_per_min"));
            }
        }
        return world;
    }

    private SiteStats summarize(SiteSample last, List<SiteSample> history, SiteSample? old, long dt) {
        SiteStats s = new SiteStats { Last = last, Products = productsOf(last) };
        double n = history.Count;
        foreach(SiteSample h in history) {
            foreach(KeyValuePair<string, int> st in h.Status) {
                double share = st.Value / n;
                switch(st.Key) {
                    case "working":
                    case "normal":
                    case "low_power":
                        s.Working += share;
                        if(st.Key == "low_power") s.Power += share;
                        break;
                    case "no_power": s.Power += share; break;
                    case "no_fuel": s.Fuel += share; break;
                    case "disabled":
                    case "disabled_by_script":
                    case "disabled_by_control_behavior": s.Disabled += share; break;
                    case "no_minable_resources": s.Depleted += share; break;
                    case "full_burnt_result_output":
                    case "full_burned_result_output": s.BurntFull += share; break;
                    case "full_output":
                    case "waiting_for_space_in_destination": s.OutputFull += share; break;
                }
            }
            foreach(KeyValuePair<string, double> m in h.Missing) s.Missing[m.Key] = s.Missing.GetValueOrDefault(m.Key) + m.Value / n;
            foreach(KeyValuePair<string, double> m in h.Near) s.Near[m.Key] = s.Near.GetValueOrDefault(m.Key) + m.Value / n;
            foreach(KeyValuePair<string, double> m in h.Full) s.Full[m.Key] = s.Full.GetValueOrDefault(m.Key) + m.Value / n;
        }

        // Ersatzwert: Anteil der arbeitenden Maschinen. Besser ist der Zuwachs fertiger Zyklen gegen das Moegliche,
        // denn eine Maschine kann bei jedem Blick "working" sein und trotzdem jede fuenfte Minute stehen.
        s.Utilization = s.Active > 0 ? Math.Min(1, s.Working / s.Active) : 0;
        if(old != null && !last.Mine && dt >= minWindowTicks && old.Machines == last.Machines && last.Done >= old.Done
                && proto.Recipes.TryGetValue(last.Recipe, out RecipeProto? recipe) && recipe.EnergyRequired > 0) {
            double possible = last.Speed / recipe.EnergyRequired * dt / 60;
            if(possible > 0) s.Utilization = Math.Min(1, (last.Done - old.Done) / possible);
        }
        return s;
    }

    private List<string> productsOf(SiteSample s) {
        if(s.Mine) return s.MinedProducts ?? new List<string>();
        List<string> list = new List<string>();
        if(!proto.Recipes.TryGetValue(s.Recipe, out RecipeProto? r)) return list;
        foreach(RecipeIo p in r.Products) {
            if(RecipeIndex.NetOutput(r, p.Name) > 0 && !list.Contains(p.Name)) list.Add(p.Name);
        }
        return list;
    }

    // ------------------------------------------------------------------ Bedarf

    private static int trainDemands(JsonElement trains, string surface, List<Demand> outp) {
        Dictionary<string, Demand> byName = new Dictionary<string, Demand>(StringComparer.Ordinal);
        int count = 0;
        foreach(JsonElement t in Json.Array(trains, "waiting")) {
            string on = Json.Str(t, "surface");
            if(on.Length > 0 && on != surface) continue;
            long ticks = (long)Json.Num(t, "ticks");
            if(ticks < minWaitTicks) continue;
            string station = Json.Str(t, "station");
            if(station.Length > 0) {
                StationLabel label = StationNames.Parse(station);
                // Nur Beladestationen: ein leerer Zug vor einem Parkplatz sucht keine Ware.
                if(label.Item == null || !label.Provides) continue;
                count++;
                add(byName, station, label.Item, station, ticks);
                continue;
            }
            count++;
            foreach(JsonElement w in Json.Array(t, "wants")) add(byName, Json.Str(w, "name"), Json.Str(w, "name"), null, ticks);
        }
        outp.AddRange(byName.Values);
        return count;
    }

    /// <summary>Aeltere Mods melden nur "Ziel voll"; ohne Ladung und mit einer Beladestation als Ziel ist es derselbe Fall.</summary>
    private int legacyTrainDemands(string surface, List<Demand> outp) {
        JobPayload? derived = view.Get("trains_derived");
        if(derived == null) return 0;
        Dictionary<string, Demand> byName = new Dictionary<string, Demand>(StringComparer.Ordinal);
        int count = 0;
        foreach(JsonElement p in Json.Array(derived.Data, "problems")) {
            if(Json.Str(p, "state") != "destination_full" || Json.Array(p, "cargo").Any()) continue;
            string on = Json.Str(p, "surface");
            if(on.Length > 0 && on != surface) continue;
            string station = Json.Str(p, "schedule_station");
            StationLabel label = StationNames.Parse(station);
            if(label.Item == null || !label.Provides) continue;
            count++;
            add(byName, station, label.Item, station, Json.Int(p, "stuck_seconds") * 60L);
        }
        outp.AddRange(byName.Values);
        return count;
    }

    private static void add(Dictionary<string, Demand> map, string key, string item, string? station, long ticks) {
        if(!map.TryGetValue(key, out Demand? d)) map[key] = d = new Demand { Item = item, Station = station };
        d.Trains++;
        d.WaitTicks = Math.Max(d.WaitTicks, ticks);
    }

    private List<UndeliveredItem> chestDemands(State state, string surface, long tick, World world, List<Demand> outp) {
        List<UndeliveredItem> list = new List<UndeliveredItem>();
        JobPayload? requests = view.Get("requests", surface);
        if(requests == null) return list;

        HashSet<string> open = new HashSet<string>(StringComparer.Ordinal);
        foreach(JsonProperty r in Json.Object(requests.Data, "items")) {
            int chests = Json.Int(r.Value, "unavailable");
            // Das Netz hat die Ware, die Roboter sind nur noch nicht da.
            if(chests <= 0) continue;
            open.Add(r.Name);
            // Was beim Start des Dashboards schon fehlte, fehlt nicht erst seit eben.
            if(!state.ChestSince.TryGetValue(r.Name, out long since)) {
                since = tick == state.FirstTick ? tick - minChestTicks : tick;
                state.ChestSince[r.Name] = since;
            }
            if(tick - since < minChestTicks) continue;

            world.UndeliveredItems.Add(r.Name);
            List<MapPos> positions = new List<MapPos>();
            foreach(JsonElement p in Json.Array(r.Value, "pos")) {
                if(p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2) {
                    positions.Add(new MapPos((int)p[0].GetDouble(), (int)p[1].GetDouble()));
                }
            }
            list.Add(new UndeliveredItem {
                Item = r.Name, Chests = chests, Empty = Json.Int(r.Value, "empty"),
                Missing = Json.Num(r.Value, "missing"), Positions = positions
            });
            outp.Add(new Demand { Item = r.Name, Chests = chests, WaitTicks = tick - since });
        }
        foreach(string gone in state.ChestSince.Keys.Where(k => !open.Contains(k)).ToList()) state.ChestSince.Remove(gone);
        list.Sort((a, b) => b.Chests != a.Chests ? b.Chests.CompareTo(a.Chests) : string.CompareOrdinal(a.Item, b.Item));
        return list;
    }

    private void labDemands(string surface, JobPayload? sites, List<Demand> outp) {
        JobPayload? research = view.Get("research_state", surface);
        if(sites == null || research == null || Json.Int(research.Data, "queue_len") == 0) return;
        JsonElement labs = Json.Sub(sites.Data, "labs");
        int total = Json.Int(labs, "total");
        foreach(KeyValuePair<string, double> m in Json.NumMap(labs, "miss")) {
            if(m.Value >= total * 0.5) outp.Add(new Demand { Item = m.Key, Research = true });
        }
    }

    private static List<MixedTrain> mixedTrains(JsonElement trains, string surface) {
        List<MixedTrain> list = new List<MixedTrain>();
        foreach(JsonElement t in Json.Array(trains, "mixed")) {
            long ticks = (long)Json.Num(t, "ticks");
            if(ticks < 10 * 3600 || Json.Str(t, "surface") != surface) continue;
            List<TrainCargo> cargo = new List<TrainCargo>();
            foreach(JsonElement c in Json.Array(t, "cargo")) cargo.Add(new TrainCargo(Json.Str(c, "name"), Json.Num(c, "count")));
            list.Add(new MixedTrain {
                Id = (long)Json.Num(t, "id"), Station = Json.Str(t, "at"), WaitSeconds = ticks / 60,
                Position = new MapPos(Json.Int(t, "x"), Json.Int(t, "y")), Cargo = cargo
            });
        }
        return list;
    }

    // ------------------------------------------------------------ Ursachensuche

    private List<Bottleneck> collect(List<Demand> demands, World world, out Dictionary<string, Root> chestRoots) {
        chestRoots = new Dictionary<string, Root>(StringComparer.Ordinal);
        Dictionary<string, (Root Root, List<BlockedItem> Blocked)> groups =
            new Dictionary<string, (Root, List<BlockedItem>)>(StringComparer.Ordinal);

        foreach(Demand d in demands) {
            List<MapPos>? refs = null;
            if(d.Station != null) refs = positions(world.Stops.Where(s => s.Name == d.Station));
            else if(d.Trains > 0) refs = positions(world.Stops.Where(s => s.Provides && s.Item == d.Item));
            Root root = search(d.Item, refs, world, new HashSet<string>(StringComparer.Ordinal), new List<BottleneckStep>());
            if(d.Chests > 0) chestRoots[d.Item] = root;

            string key = root.Item + "|" + root.Kind;
            if(!groups.TryGetValue(key, out (Root Root, List<BlockedItem> Blocked) g)) {
                g = (root, new List<BlockedItem>());
                groups[key] = g;
            }
            int same = g.Blocked.FindIndex(b => b.Item == d.Item);
            BlockedItem entry = new BlockedItem {
                Item = d.Item, Trains = d.Trains, Chests = d.Chests, Research = d.Research,
                WaitSeconds = d.WaitTicks / 60, Chain = root.Chain
            };
            if(same < 0) g.Blocked.Add(entry);
            else {
                BlockedItem b = g.Blocked[same];
                g.Blocked[same] = b with {
                    Trains = b.Trains + d.Trains, Chests = b.Chests + d.Chests, Research = b.Research || d.Research,
                    WaitSeconds = Math.Max(b.WaitSeconds, entry.WaitSeconds)
                };
            }
        }

        List<Bottleneck> list = new List<Bottleneck>();
        foreach((Root root, List<BlockedItem> blocked) in groups.Values) {
            int trains = blocked.Sum(b => b.Trains), chests = blocked.Sum(b => b.Chests);
            bool research = blocked.Any(b => b.Research);
            blocked.Sort((a, b) => weight(b).CompareTo(weight(a)));
            world.Flows.TryGetValue(root.Item, out (double P, double C) flow);
            list.Add(new Bottleneck {
                Item = root.Item, Kind = root.Kind, Reason = root.Reason, Action = root.Action,
                Minor = root.Kind == "not_started" || (trains == 0 && !research && chests < 3),
                Score = blocked.Sum(weight),
                Machines = root.Producers.Sum(p => p.Last.Machines),
                Disabled = (int)Math.Round(root.Producers.Sum(p => p.Disabled)),
                Utilization = root.Utilization is double u ? Math.Round(u, 2) : null,
                ProducedPerMin = Math.Round(flow.P, 1), ConsumedPerMin = Math.Round(flow.C, 1),
                Position = root.Position,
                Trains = trains, Chests = chests, Research = research, Blocked = blocked
            });
        }
        list.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : string.CompareOrdinal(a.Item, b.Item));
        return list;
    }

    /// <summary>Forschung zaehlt am meisten, dann Zuege; Kisten sind meist einzelne Maschinen.</summary>
    private static double weight(BlockedItem b) => (b.Research ? 8 : 0) + b.Trains * 3 + Math.Min(6, b.Chests * 0.5);

    private static List<MapPos> positions(IEnumerable<Stop> stops) {
        List<MapPos> list = new List<MapPos>();
        foreach(Stop s in stops) list.Add(s.Position);
        return list;
    }

    /// <summary>
    /// Eine Stufe der Suche. <paramref name="refs"/> sind die Stellen, an denen die Ware ankommen muesste; ohne
    /// sie (Roboternetz) kommen alle Hersteller infrage.
    /// </summary>
    private Root search(string item, List<MapPos>? refs, World world, HashSet<string> seen, List<BottleneckStep> chain) {
        seen.Add(item);
        List<SiteStats> producers = producersOf(item, refs, world);
        if(producers.Count == 0 && world.Flows.TryGetValue(item, out (double P, double C) flow) && flow.P > 0) {
            // Mods vor 0.8.0 melden Bohrer nicht je Ware. "Wird nirgends hergestellt" waere dann schlicht falsch.
            return done(item, "mined", $"kommt mit {flow.P:0}/min aus Bohrern oder Pumpen und das reicht nicht",
                "Förderung prüfen", producers, chain);
        }
        if(producers.Count == 0) {
            return done(item, "not_produced", "wird nirgends hergestellt", "Produktion aufbauen", producers, chain);
        }

        List<SiteStats> live = producers.Where(p => p.Last.EverRun > 0).ToList();
        if(live.Count == 0) return neverRan(item, producers, world, seen, chain);
        producers = live;

        double active = producers.Sum(p => p.Active);
        int disabled = (int)Math.Round(producers.Sum(p => p.Disabled));
        if(active < 0.5) {
            return done(item, "disabled", $"alle {producers.Sum(p => p.Last.Machines)} Maschinen sind per Schaltung aus",
                "Schaltbedingung prüfen", producers, chain, 0);
        }
        // Gewichtet nach Maschinen: ein kleiner stehender Nebenblock sagt nichts ueber die Stufe.
        double utilization = producers.Sum(p => p.Utilization * p.Active) / active;
        if(utilization >= saturated) return tooFew(item, producers, disabled, utilization, chain);

        // Was haelt die Maschinen auf? Der groesste Posten gewinnt.
        Dictionary<string, double> blockers = new Dictionary<string, double>(StringComparer.Ordinal);
        double ownFull = 0;
        foreach(SiteStats p in producers) {
            if(p.OutputFull <= 0) continue;
            string? other = blockingProduct(p, item);
            if(other == null) ownFull += p.OutputFull;
            else blockers[other] = blockers.GetValueOrDefault(other) + p.OutputFull;
        }
        Dictionary<string, double> missing = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach(SiteStats p in producers) {
            foreach(KeyValuePair<string, double> m in p.Missing) missing[m.Key] = missing.GetValueOrDefault(m.Key) + m.Value;
        }
        double starving = missing.Count == 0 ? 0 : missing.Values.Max();
        (string Name, double Share) blocker = top(blockers);
        double burnt = producers.Sum(p => p.BurntFull), power = producers.Sum(p => p.Power);
        double fuel = producers.Sum(p => p.Fuel), depleted = producers.Sum(p => p.Depleted);
        double worst = new[] { starving, blocker.Share, burnt, power, fuel, depleted, ownFull }.Max();

        // Nichts davon ist nennenswert: die Maschinen laufen, es sind nur zu wenige.
        if(worst < active * 0.04) return tooFew(item, producers, disabled, utilization, chain);

        if(blocker.Share == worst) {
            bool mine = producers.All(p => p.Last.Mine);
            chain.Add(new BottleneckStep { Item = item, Note = $"{blocker.Name} läuft über" });
            chain.Add(new BottleneckStep { Item = blocker.Name, Note = "voll" });
            return new Root {
                Item = blocker.Name, Kind = "blocked",
                Reason = $"ist voll und hält {count(blocker.Share, mine ? "Bohrer" : "Maschine", mine ? "Bohrer" : "Maschinen")} an, die auch {item} liefern",
                Action = $"{blocker.Name} abführen oder verbrauchen",
                Producers = producers, Utilization = utilization, Position = where(producers, p => p.OutputFull), Chain = chain
            };
        }
        if(starving == worst) return follow(item, producers, missing, world, seen, chain, utilization);
        if(burnt == worst) {
            return done(item, "burnt_output", $"{count(burnt, "Maschine steht", "Maschinen stehen")}, weil die Asche nicht abfließt",
                "Verbrennungsrückstände abführen", producers, chain, utilization);
        }
        if(power == worst) {
            return done(item, "power", $"{count(power, "Maschine hat", "Maschinen haben")} zu wenig Strom",
                "Stromanschluss prüfen", producers, chain, utilization);
        }
        if(fuel == worst) {
            return done(item, "fuel", $"{count(fuel, "Maschine hat", "Maschinen haben")} keinen Brennstoff",
                "Brennstoffzufuhr prüfen", producers, chain, utilization);
        }
        if(depleted == worst) {
            return done(item, "depleted", $"{count(depleted, "Bohrer steht", "Bohrer stehen")} auf leerem Feld",
                "neues Feld erschließen", producers, chain, utilization);
        }
        return done(item, "transport", "wird genug hergestellt, die Maschinen stehen mit vollem Ausgang",
            "Weg von den Maschinen zur Station oder ins Roboternetz prüfen", producers, chain, utilization);
    }

    /// <summary>Den Maschinen fehlt etwas: weiter zur knappen Zutat, oder hier Schluss, wenn es keine gibt.</summary>
    private Root follow(string item, List<SiteStats> producers, Dictionary<string, double> missing, World world,
            HashSet<string> seen, List<BottleneckStep> chain, double utilization) {
        List<KeyValuePair<string, double>> order = missing.OrderByDescending(m => m.Value)
            .ThenBy(m => m.Key, StringComparer.Ordinal).ToList();
        KeyValuePair<string, double> first = order[0];
        double near = producers.Sum(p => p.Near.GetValueOrDefault(first.Key));
        if(near >= first.Value * 0.6) {
            return done(item, "inserter", $"{first.Key} liegt in der Kiste daneben, der Greifarm kommt nicht nach",
                "schnelleren oder zweiten Greifarm setzen", producers, chain, utilization);
        }

        bool cycle = false;
        foreach(KeyValuePair<string, double> m in order) {
            // Eine Zutat, die nur nebenbei ab und zu fehlt, ist nicht der Grund.
            if(m.Value < first.Value * 0.25) break;
            SiteStats at = producers.OrderByDescending(p => p.Missing.GetValueOrDefault(m.Key)).First();
            (bool scarce, List<MapPos>? refs) = supply(m.Key, at, world);
            if(!scarce) continue;
            if(seen.Contains(m.Key)) { cycle = true; continue; }
            if(chain.Count >= maxDepth) break;
            chain.Add(new BottleneckStep { Item = item, Note = $"wartet auf {m.Key}" });
            return search(m.Key, refs, world, seen, chain);
        }

        if(cycle) {
            return done(item, "cycle", $"braucht {first.Key}, und das braucht wieder {item}: der Kreislauf trägt sich nicht",
                "Kreislauf von Hand anfüllen oder vergrößern", producers, chain, utilization);
        }
        chain.Add(new BottleneckStep { Item = item, Note = $"wartet auf {first.Key}" });
        chain.Add(new BottleneckStep { Item = first.Key, Note = "vorhanden, kommt nicht an" });
        return new Root {
            Item = first.Key, Kind = "transport",
            Reason = $"ist genug da, kommt aber nicht schnell genug zu {item}",
            Action = $"Lieferung prüfen: Zug, Band, Rohr oder Greifarm vor {item}",
            Producers = producers, Utilization = null,
            Position = where(producers, p => p.Missing.GetValueOrDefault(first.Key)), Chain = chain
        };
    }

    /// <summary>
    /// Maschinen, die noch nie etwas fertiggestellt haben: ein Block im Bau, oft absichtlich noch aus. Das ist
    /// keine Stoerung. Interessant ist, was ihn als Naechstes bremst, also geht es mit der knappen Zutat weiter.
    /// Gibt es keine, bleibt nur der ruhige Hinweis "noch nicht in Betrieb".
    /// </summary>
    private Root neverRan(string item, List<SiteStats> producers, World world, HashSet<string> seen, List<BottleneckStep> chain) {
        Dictionary<string, (double Machines, SiteStats At)> missing =
            new Dictionary<string, (double, SiteStats)>(StringComparer.Ordinal);
        foreach(SiteStats p in producers) {
            foreach(KeyValuePair<string, double> m in p.Missing) {
                missing.TryGetValue(m.Key, out (double Machines, SiteStats At) old);
                missing[m.Key] = (old.Machines + m.Value, old.At ?? p);
            }
        }
        foreach(KeyValuePair<string, (double Machines, SiteStats At)> m in missing
                .OrderByDescending(m => m.Value.Machines).ThenBy(m => m.Key, StringComparer.Ordinal)) {
            if(seen.Contains(m.Key) || chain.Count >= maxDepth) continue;
            (bool scarce, List<MapPos>? refs) = supply(m.Key, m.Value.At, world);
            if(!scarce) continue;
            chain.Add(new BottleneckStep { Item = item, Note = $"noch nicht in Betrieb, wartet auf {m.Key}" });
            return search(m.Key, refs, world, seen, chain);
        }
        int machines = producers.Sum(p => p.Last.Machines);
        return done(item, "not_started",
            $"noch nicht in Betrieb: {(machines == 1 ? "die Maschine ist" : $"alle {machines} Maschinen sind")} noch nie gelaufen",
            "Block anschließen, wenn er gebraucht wird", producers, chain, 0);
    }

    /// <summary>
    /// Ob eine Zutat wirklich knapp ist, und wo sie herkommen muesste. Entscheidend ist der Weg: per Zug, per
    /// Roboter oder aus dem eigenen Block.
    /// </summary>
    private (bool Scarce, List<MapPos>? Refs) supply(string item, SiteStats at, World world) {
        if(at.Last.Position is MapPos pos) {
            bool byTrain = world.Stops.Any(s => !s.Provides && s.Item == item && s.Position.DistanceTo(pos) <= stationRadius);
            List<Stop> loading = byTrain
                ? world.Stops.Where(s => s.Provides && s.Item == item).ToList() : new List<Stop>();
            if(loading.Count > 0) {
                // Das Limit einer Beladestation oeffnet erst bei einer vollen Ladung: offen heisst, es liegt Ware bereit.
                bool ready = loading.Any(s => s.Limit < 0 || s.Limit > s.Trains);
                return (!ready, positions(loading));
            }
        }
        if(world.UndeliveredItems.Contains(item)) return (true, null);

        List<MapPos>? refs = at.Last.Position is MapPos p ? new List<MapPos> { p } : null;
        List<SiteStats> producers = producersOf(item, refs, world);
        double active = producers.Sum(s => s.Active);
        if(active <= 0) return (true, refs);
        // Steht die Haelfte der Hersteller mit vollem Ausgang, ist genug da.
        double full = producers.Sum(s => blockingProduct(s, item) == null ? s.OutputFull : 0);
        return (full < active * 0.5, refs);
    }

    /// <summary>Hersteller in der Naehe der angegebenen Stellen; gibt es dort keine, alle.</summary>
    private List<SiteStats> producersOf(string item, List<MapPos>? refs, World world) {
        if(!world.ByProduct.TryGetValue(item, out List<SiteStats>? all)) return new List<SiteStats>();
        // Verbrennen und Recyceln liefern nebenbei auch Ware, stellen sie aber nicht her. Faesser gibt es nur so.
        List<SiteStats> made = all.Where(s => s.Last.Mine || !proto.Recipes.TryGetValue(s.Last.Recipe, out RecipeProto? r)
            || !RecipeIndex.IsDisposal(r)).ToList();
        if(made.Count > 0) all = made;
        if(refs == null || refs.Count == 0) return all;
        List<SiteStats> close = all.Where(s => s.Last.Position is MapPos p && refs.Any(r => r.DistanceTo(p) <= siteRadius)).ToList();
        return close.Count > 0 ? close : all;
    }

    /// <summary>
    /// Welches ANDERE Produkt den Ausgang verstopft, null wenn es das gesuchte selbst ist. Die gesuchte Ware ist
    /// knapp; steht ein Bohrer mit zwei Produkten, kann es also nur das andere sein.
    /// </summary>
    private static string? blockingProduct(SiteStats s, string item) {
        if(s.Products.Count < 2) return null;
        (string Name, double Share) measured = top(s.Full);
        if(measured.Share > 0) return measured.Name == item ? null : measured.Name;
        return s.Last.Mine ? s.Products.FirstOrDefault(p => p != item) : null;
    }

    private Root tooFew(string item, List<SiteStats> producers, int disabled, double utilization, List<BottleneckStep> chain) {
        int machines = producers.Sum(p => p.Last.Machines);
        bool mine = producers.All(p => p.Last.Mine);
        string noun = mine ? "Bohrer" : machines == 1 ? "Maschine" : "Maschinen";
        string reason = $"{machines - disabled} {noun} {(machines - disabled == 1 ? "läuft" : "laufen")} zu {utilization * 100:0} % und das reicht nicht";
        if(disabled > 0) reason += $", {disabled} {(disabled == 1 ? "ist" : "sind")} per Schaltung aus";
        return done(item, "too_few", reason, mine ? "mehr Bohrer setzen" : "mehr Maschinen oder Module", producers, chain, utilization);
    }

    private static Root done(string item, string kind, string reason, string action, List<SiteStats> producers,
            List<BottleneckStep> chain, double? utilization = null) {
        chain.Add(new BottleneckStep { Item = item, Note = reason });
        return new Root {
            Item = item, Kind = kind, Reason = reason, Action = action, Producers = producers,
            Utilization = utilization, Position = where(producers, p => p.Active), Chain = chain
        };
    }

    private static MapPos? where(List<SiteStats> producers, Func<SiteStats, double> weight) =>
        producers.Count == 0 ? null : producers.OrderByDescending(weight).First().Last.Position;

    private static (string Name, double Share) top(Dictionary<string, double> map) {
        (string Name, double Share) best = ("", 0);
        foreach(KeyValuePair<string, double> kv in map) {
            if(kv.Value > best.Share || (kv.Value == best.Share && string.CompareOrdinal(kv.Key, best.Name) < 0)) best = (kv.Key, kv.Value);
        }
        return best;
    }

    private static string count(double machines, string one, string many) {
        int n = Math.Max(1, (int)Math.Round(machines));
        return $"{n} {(n == 1 ? one : many)}";
    }
}

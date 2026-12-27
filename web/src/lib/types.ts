// Spiegelt die JSON-Snapshots des Collectors (Plan §3).
export interface Snapshot { job: string; saveId: string; ts: number; payload: any; }

export interface Accumulators {
  count: number; energy: number; capacity: number; // J
  charge_rate: number; discharge_rate: number;     // W (1-Min-Mittel)
}
export interface PowerNetwork {
  id: number; production: number; consumption: number; satisfaction: number;
  capacity?: number; // max. Generator-Nennleistung (W); Solar/Akkus nicht enthalten
  accumulators?: Accumulators | null;
  by_producer: Record<string, number>; by_consumer_group: Record<string, number>;
}
export interface TrainCargo { name: string; count: number; }
export interface TrainProblem {
  id: number; surface?: string; state: string;
  schedule_station?: string; cargo?: TrainCargo[];
}
export interface StallItem { item: string; reason: string; machines_affected: number; since_seconds: number; }

// Eine Item-Gruppe aus assemblers.lua (by_item). `missing` fehlt, solange keine
// Maschine der Gruppe hungert — nur dann liest das Snippet die Zutatenpuffer.
export interface AssemblerGroup {
  total: number;
  status: Record<string, number>;
  avg_speed: number;
  recipes: Record<string, number>;
  starving?: number;
  missing?: Record<string, number>;
}

// --- Supply Chain Planner ---
export interface RecipeIo { name: string; type: string; amount: number }

export interface SupplyChain {
  id: number;
  targetItem: string;
  recipeName: string;
  name: string | null;
  surface: string;
  targetPerMin: number | null;
  nodes: SupplyNode[];
  createdAt: string;
  updatedAt: string;
}

// Woher das Rezept einer Stelle kommt: selbst gewaehlt, vom Zerlegen-Button
// gesetzt, oder bewusst abweichend nur an dieser einen Stelle.
export type SupplyOrigin = "manual" | "auto" | "detached";

export interface SupplyNode {
  id?: number;
  itemName: string;
  itemType: string;
  amountPerCraft: number;
  source: "local" | "train" | "ignore";
  childRecipe: string | null;
  origin: SupplyOrigin;
  children: SupplyNode[];
  state?: SupplyNodeState | null;
}

export type SupplyStatus =
  "train" | "onsite" | "running" | "ignored" | "ref" | "ready" | "waiting" | "research" | "mine" | "open";

// Live vom Server berechnet, wird nie zurueckgeschickt.
export interface SupplyNodeState {
  status: SupplyStatus;
  refPath: string | null; // "0.3.1", leer = Zielitem der Chain
  cycle: boolean;
  added: boolean;
  stations: number;
  machines: number;
  tier: RecipeTier | null;
  missing: string[];
  techs: string[];
  requiredPerMin: number | null;
  reason: OpenReason | null;
  note: string | null;
}

export type OpenReason = "mine" | "burnt" | "unplanned" | "unreachable" | "no_recipe";
export type RecipeTier = "available" | "researchable" | "out_of_reach" | "locked";

export interface RecipeOption {
  name: string;
  energy: number;
  category: string | null;
  allowProductivity: boolean;
  standard: boolean;
  disposal: boolean;
  byproduct: boolean;
  tier: RecipeTier;
  techs: string[];
  machineCount: number;
  ingredients: RecipeIo[];
  products: RecipeIo[];
}

export interface MachineEstimate {
  building: string | null; count: number; measured: boolean; needsModules: boolean;
}

export interface BlockStation {
  key: string;
  item: string;
  type: string;
  role: "deliver" | "request";
  station: string;
  /** So warm muss das Fluid laut Rezept mindestens sein. */
  minTemperature: number | null;
  choices: { name: string; trains: number }[];
  included: boolean;
  /** Haltestellen im Block, mehr als eine bei großen Mengen. */
  stops: number;
  train: boolean;
  onSite: boolean;
  noTrain: "delivery" | "no_supplier" | "long_train" | null;
}

/** block: Zug holt es, voll = Stillstand. overflow: Überschuss wird vernichtet. drain: alles wird vernichtet. */
export type ByproductMode = "block" | "overflow" | "drain";

/** Mit dem Zug, im Block selbst hergestellt oder ein offenes Rohr zum Anschließen. */
export type IngredientSource = "station" | "make" | "open";

/** Maschinen, die im Block eine Zutat herstellen. */
export interface SiteMachines {
  item: string;
  recipe: string;
  building: string;
  count: number;
}

export interface WareFlow {
  item: string;
  type: string;
  role: "deliver" | "request";
  perMin: number;
  stations: number;
  byproduct: boolean;
  mode: ByproductMode | null;
  modes: ByproductMode[];
  /** Woher eine Zutat kommt und was dafür möglich ist. */
  source: IngredientSource | null;
  sources: IngredientSource[];
  /** Brennstoff der Maschinen oder dessen Asche, nicht Teil des Rezepts. */
  fuel: boolean;
}

export interface BuildingChoice {
  name: string;
  width: number;
  height: number;
  buildable: boolean;
  craftsPerMin: number;
  module: string | null;
  moduleCount: number;
}

export interface ProductionPlan {
  machines: number;
  building: string;
  buildings: BuildingChoice[];
  ok: boolean;
  failure: string | null;
  failureItem: string | null;
  fits: number | null;
  /** Unter 1: mehr Inserter passen nicht an die Maschinen, so weit laufen sie. */
  load: number;
  flows: WareFlow[];
  rows: number;
  /** Belts, auf denen viele Zutaten gemischt im Kreis fahren. */
  rings: number;
  /** Größe des Blocks in Zellen. */
  cellsWide: number;
  cellsHigh: number;
  powerW: number;
  /** Was der Block nebenbei für sich selbst herstellt. */
  site: SiteMachines[];
  /** Eine Zutat entsteht aus dem Produkt: Dieser Vorrat liegt als Bestellung in jedem der Gebäude. */
  starter: { item: string; building: string; each: number; buildings: number } | null;
  /** Name der Anordnung; dichte beginnen mit „dense“. */
  variant: string;
}

export interface StationBlockPlan {
  recipe: string;
  label: string;
  stations: BlockStation[];
  /** false: der Mod meldet keine Zuggruppen, die Namen folgen nur dem Schema. */
  trainDataKnown: boolean;
  error: "no_stations" | "too_many_stations" | "no_layout" | null;
  /** null, wenn nur Stationen gefragt waren. */
  production: ProductionPlan | null;
  maxStations: number;
  trains: number;
  entities: number;
  blueprint: string | null;
  /** Kennung des Strings, damit ein Testlauf zu genau diesem Block gehört. */
  blueprintId: string | null;
}

export interface BlockTestFlow {
  item: string;
  type: string;
  planned: number | null;
  /** Verbraucht oder hergestellt, ohne das Füllen der Puffer. */
  actual: number;
  /** An den Stationen aus- oder eingeladen. */
  moved: number;
  /** Von diesem Produkt entsteht deutlich weniger als geplant. */
  short: boolean;
}

export interface BlockTestReport {
  verdict: "ok" | "filling" | "slow" | "idle" | "problems";
  phase: "warmup" | "measure" | "done";
  minutes: number;
  totalMinutes: number;
  machines: number;
  working: number;
  workingNow: number;
  /** Leistung gegen den Plan, 1 = wie berechnet. */
  load: number;
  siteMachines: number;
  siteWorking: number;
  causes: { count: number; load: number; status: string; share: number; missing: string[]; x: number; y: number }[];
  inputs: BlockTestFlow[];
  outputs: BlockTestFlow[];
  /** Selbst hergestellte Zutaten, von denen der Block noch Vorrat anlegt. */
  filling: string[];
  problems: { code: string; name: string; detail: string; count: number; x: number | null; y: number | null }[];
}

/** Aufbau und Messung eines Blocks in einer eigenen Factorio-Instanz. */
export interface BlockTestStatus {
  blueprintId: string;
  label: string;
  state: "loading" | "running" | "done" | "cancelled" | "failed";
  error: "timeout" | "crashed" | "error" | null;
  output: string | null;
  seconds: number;
  limitSeconds: number;
  measureMinutes: number;
  /** Zeitlimit erreicht, der Bericht ist nur ein Zwischenstand. */
  cutShort: boolean;
  cleanedUp: boolean;
  report: BlockTestReport | null;
}

export interface BlockTestAnswer {
  /** Warum es hier keinen Test gibt. */
  unavailable?: "disabled" | "no_factorio" | "no_mods" | null;
  /** Es läuft schon ein anderer Test. */
  busy?: boolean;
  status: BlockTestStatus | null;
}

export interface BlueprintRequest {
  surface: string;
  recipe: string;
  item: string;
  trains: boolean;
  include: Record<string, boolean>;
  names: Record<string, string>;
  /** 0 = nur Stationen. */
  machines: number;
  /** So viele Maschinen wie möglich, `machines` gilt dann nicht. */
  most?: boolean;
  /** Größe des Blocks in 128×128-Zellen. */
  cellsWide?: number;
  cellsHigh?: number;
  building?: string;
  byproducts: Record<string, ByproductMode>;
  /** Zutat → Herkunft; ohne Eintrag entscheidet `include`. */
  sources: Record<string, IngredientSource>;
}

/** Womit neue Loks losfahren; gilt für alle Blueprints. */
export interface LocomotiveFuel {
  /** null = womit die Züge der Ware schon fahren. */
  item: string | null;
  count: number;
  usual: string | null;
  choices: { name: string; trains: number; max: number }[];
}

/** Antwort des Mods, wenn ein Blueprint ins Spiel geschickt wurde. */
export interface BlueprintSent {
  result: "ok" | "rejected";
  where?: "hand" | "inventory" | "library";
  reason?: string;
  player?: string;
  players?: string[];
  label?: string;
  replaced?: string;
}

export interface BuildVariant {
  recipe: string;
  status: "ready" | "waiting" | "research";
  tier: RecipeTier;
  standard: boolean;
  missing: string[];
  localOnly: string[];
  cycle: string[];
  techs: string[];
  ingredients: RecipeIo[];
  chains: number[];
  places: number;
  requiredPerMin: number | null;
  machines: MachineEstimate | null;
}

export interface BuildEntry {
  item: string;
  type: string;
  section: "ready" | "waiting" | "research" | "open";
  reason: OpenReason | null;
  note: string | null;
  level: number;
  unlocks: number;
  later: boolean;
  requestStations: number;
  requiredPerMin: number | null;
  chains: number[];
  variants: BuildVariant[];
}

export interface SupplyDemand {
  item: string;
  type: string;
  supply: "train" | "onsite" | "running";
  stations: number;
  machines: number;
  requestStations: number;
  noSource: boolean;
  requiredPerMin: number | null;
  producedPerMin: number;
  consumedPerMin: number;
  chains: number[];
}

export interface RequestedItem {
  item: string; type: string; stations: number; machines: number; later: boolean; planned: boolean;
}

export interface ChainSummary {
  id: number;
  status: "open" | "train" | "onsite" | "running";
  ready: number; waiting: number; research: number; open: number;
}

export interface BuildListData {
  entries: BuildEntry[];
  supplies: SupplyDemand[];
  requested: RequestedItem[];
  chains: ChainSummary[];
  onSite: string[];
  suggestions: { item: string; machines: number }[];
  missingData: string[];
  exactAvailability: boolean;
}

export type ItemFlag = "onsite" | "later" | "dismissed";

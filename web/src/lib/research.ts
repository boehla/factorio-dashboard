import { useEffect, useSyncExternalStore } from "react";
import type { ResearchQueue } from "./types";
import { plannerApi } from "./planner";

// Ein Stand für alle Knöpfe: In der Bauliste stehen schnell Dutzende.
let state: ResearchQueue | null = null;
let users = 0;
let timer: ReturnType<typeof setInterval> | undefined;
const listeners = new Set<() => void>();

function set(next: ResearchQueue) {
  state = next;
  listeners.forEach(l => l());
}
// Ein älterer Server kennt die Abfrage nicht, dann bleiben die Knöpfe weg.
const refresh = () => { plannerApi.researchQueue().then(set).catch(() => { }); };
const subscribe = (listener: () => void) => {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
};

export function useResearchQueue(): ResearchQueue | null {
  useEffect(() => {
    if(users++ === 0) {
      refresh();
      timer = setInterval(refresh, 15000);
    }
    return () => { if(--users === 0) clearInterval(timer); };
  }, []);
  return useSyncExternalStore(subscribe, () => state);
}

const REJECTED: Record<string, string> = {
  no_rcon: "Dafür muss im Dashboard RCON eingerichtet sein.",
  game_offline: "Der Spielserver antwortet nicht.",
  mod_too_old: "Dafür braucht der Server den Mod fdash-exporter ab Version 0.7.0.",
  missing: "Diese Forschung gibt es im Spiel nicht.",
  done: "Ist schon erforscht.",
  disabled: "Diese Forschung ist im Spiel gesperrt.",
  queued: "Steht schon in der Warteschlange.",
  trigger: "Das erforscht kein Labor, dafür musst du im Spiel etwas tun, meist etwas herstellen oder abbauen.",
  queue_full: "Die Warteschlange ist voll.",
  queue_not_empty: "Es läuft schon eine Forschung. Einreihen kann erst der Mod fdash-exporter ab Version 0.7.0.",
  prerequisites: "Davor fehlt noch eine andere Forschung."
};

/** Reiht die Forschung im Spiel ein. Ergebnis ist der Text einer Ablehnung oder null. */
export async function startResearch(tech: string): Promise<string | null> {
  try {
    const r = await plannerApi.startResearch(tech);
    if(state && Array.isArray(r.queue)) set({ ...state, queue: r.queue });
    else if(state && r.result === "ok") set({ ...state, queue: [...state.queue, tech] });
    return r.result === "ok" ? null : REJECTED[r.reason ?? ""] ?? "Das Spiel hat die Forschung nicht angenommen.";
  } catch {
    return "Das Dashboard antwortet nicht.";
  }
}

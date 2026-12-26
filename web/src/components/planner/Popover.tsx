import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";

// Schwebendes Fenster an einem Element. Haengt an <body>, weil die Listen im
// Planner scrollen und alles darin sonst am Rand abgeschnitten wuerde.
export function Popover({ anchor, onClose, passive, className, children }:
  { anchor: HTMLElement; onClose?: () => void; passive?: boolean; className?: string; children: React.ReactNode }) {
  const ref = useRef<HTMLDivElement>(null);
  const [pos, setPos] = useState<{ left: number; top: number } | null>(null);

  useLayoutEffect(() => {
    const el = ref.current;
    if(!el) return;
    const place = () => {
      const a = anchor.getBoundingClientRect(), b = el.getBoundingClientRect();
      const left = Math.max(8, Math.min(a.left, document.documentElement.clientWidth - b.width - 8));
      const below = Math.max(8, a.bottom + 4);
      const top = below + b.height <= window.innerHeight - 8 ? below : Math.max(8, a.top - b.height - 4);
      setPos(p => p && p.left === left && p.top === top ? p : { left, top });
    };
    place();
    const ro = new ResizeObserver(place);
    ro.observe(el);
    window.addEventListener("scroll", place, true);
    window.addEventListener("resize", place);
    return () => {
      ro.disconnect();
      window.removeEventListener("scroll", place, true);
      window.removeEventListener("resize", place);
    };
  }, [anchor]);

  useEffect(() => {
    if(!onClose) return;
    const down = (e: MouseEvent) => {
      const t = e.target as Node;
      // Klick auf den Ausloeser schliesst nicht: der schaltet selbst um.
      if(!ref.current?.contains(t) && !anchor.contains(t)) onClose();
    };
    const key = (e: KeyboardEvent) => { if(e.key === "Escape") onClose(); };
    document.addEventListener("mousedown", down);
    document.addEventListener("keydown", key);
    return () => {
      document.removeEventListener("mousedown", down);
      document.removeEventListener("keydown", key);
    };
  }, [anchor, onClose]);

  return createPortal(
    <div ref={ref}
      style={{ left: pos?.left ?? 0, top: pos?.top ?? 0, opacity: pos ? 1 : 0 }}
      className={`fixed z-50 bg-gray-900 border border-gray-600 rounded shadow-xl text-gray-100
        ${passive ? "pointer-events-none" : ""} ${className ?? ""}`}>
      {children}
    </div>, document.body);
}

import { differs, itemName } from "../lib/names";

/** Name aus dem Spiel, daneben klein der interne, wenn er mehr verraet. `of` sagt, was es ist: itemName, recipeName, … */
export function GameName({ id, of = itemName }: { id: string; of?: (id: string) => string }) {
  const name = of(id);
  return <>{name}{differs(id, name) && <span className="ml-1.5 text-xs font-normal text-gray-500">{id}</span>}</>;
}

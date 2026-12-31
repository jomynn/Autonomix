/** A file name from a node's name and id: letters, digits and dashes only, so it is safe on every system. */
export function bundleName(name: string, id: string): string {
  const plain = name.normalize("NFKD").replace(/[^A-Za-z0-9]+/g, "-").replace(/^-+|-+$/g, "").slice(0, 40).toLowerCase();
  return `audit-bundle-${plain ? plain + "-" : ""}${id.replace(/[^A-Za-z0-9]/g, "").slice(0, 8)}.json`;
}

/** Hands a value to the browser as a JSON file to save. */
export function saveJson(name: string, data: unknown) {
  const url = URL.createObjectURL(new Blob([JSON.stringify(data, null, 2)], { type: "application/json" }));
  const a = document.createElement("a");
  a.href = url;
  a.download = name;
  a.click();
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

/** Said before every export: the file cannot leave these records out, or its checkpoint would prove nothing. */
export const EXPORT_WARNING = "This file will also hold records of other work, not only this node: every evidence record made between the node's first one and now. "
  + "They can contain names, paths and text from that work. Give the file only to someone who may see all of it.\n\nExport it?";

type ExportSteps = { ask: (text: string) => boolean; read: () => Promise<unknown>; save: (name: string, data: unknown) => void };

/** Asks, then reads the node's audit bundle and saves it. Returns the file's name, or null when the Owner said no; then nothing was read. */
export async function exportBundle(node: { id: string; name: string }, { ask, read, save }: ExportSteps): Promise<string | null> {
  if (!ask(EXPORT_WARNING)) return null;
  const name = bundleName(node.name, node.id);
  save(name, await read());
  return name;
}

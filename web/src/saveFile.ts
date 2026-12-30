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

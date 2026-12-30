export const AUDIT = "audit:read";

/** Adds or removes a scope. The audit scope stands alone, as on the server: choosing it drops the others, and choosing another drops it. */
export function toggleScope(chosen: string[], scope: string): string[] {
  if (chosen.includes(scope)) return chosen.filter((s) => s !== scope);
  return scope === AUDIT ? [AUDIT] : [...chosen.filter((s) => s !== AUDIT), scope];
}

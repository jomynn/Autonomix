/** For a value that older records do not have. It is said, never guessed. */
export const NOT_RECORDED = "not recorded";

/** "owner", or "access-token id name" as "token name (id 0123abcd…)". */
export function whoText(requestedBy: string | null | undefined): string {
  if (!requestedBy) return NOT_RECORDED;
  if (requestedBy === "owner") return "Owner";
  const m = /^access-token (\S+) (.+)$/.exec(requestedBy);
  return m ? `token ${m[2]} (id ${m[1].slice(0, 8)}…)` : requestedBy;
}

/** An audit that cannot be read is never shown as passed. */
export const resultText = (a: { passed: boolean | null; unreadable: boolean }): { text: string; tone: "ok" | "bad" } =>
  a.unreadable || a.passed == null ? { text: "cannot be read", tone: "bad" } : a.passed ? { text: "passed", tone: "ok" } : { text: "failed", tone: "bad" };

/** The model of an audit with its provider. "none" is the server's word for: no model answered. */
export function modelOf(a: { model: string | null; provider: string | null }): string {
  if (!a.model) return NOT_RECORDED;
  return a.provider === "none" ? `none answered (asked for ${a.model})` : `${a.model} (${a.provider ?? "provider not recorded"})`;
}

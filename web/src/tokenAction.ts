/** What the Owner can do with one access token in the list. */
export type TokenRow = { status: string; revocationRecordMissing?: boolean };

/**
 * "revoke" for an active token. "record" for a revoked one whose evidence record could not be written: the same request writes it.
 * Null otherwise: a token that is revoked and recorded, or has expired, needs nothing.
 */
export function tokenAction(t: TokenRow): "revoke" | "record" | null {
  if (t.status === "active") return "revoke";
  if (t.status === "revoked" && t.revocationRecordMissing) return "record";
  return null;
}

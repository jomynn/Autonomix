/** What /api/evidence/verify says, and the one sentence the Evidence page and the Map show for it. */
export type ChainReply = {
  ok: boolean;
  records: number;
  reason: string | null;
  checkpoint?: { status: string; message: string } | null;
  problems?: { id: number; reason: string }[] | null;
  laterRecordsConsistent?: boolean | null;
};

export type ChainNote = { level: "ok" | "note" | "bad"; text: string };

/**
 * A failed chain or checkpoint is "bad" and says why. A chain that is fine but whose checkpoint is only a baseline, or is behind the log,
 * is a "note": still ok, with the limit stated. Otherwise it is "ok".
 */
export function chainNote(c: ChainReply): ChainNote {
  if (!c.ok) {
    const gaps = (c.problems ?? []).length;
    const tail = gaps > 0 && c.laterRecordsConsistent != null
      ? c.laterRecordsConsistent ? " The records after the first problem are consistent with each other." : " Some records after the first problem are also inconsistent."
      : "";
    return { level: "bad", text: (c.reason ?? "the evidence check failed") + tail };
  }
  const s = c.checkpoint?.status;
  if (s === "baseline" || s === "writeFailed" || s === "behind") return { level: "note", text: c.checkpoint!.message };
  return { level: "ok", text: `intact · ${c.records} records` };
}

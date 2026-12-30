export type Backup = { name: string; readable: boolean; createdAt: string | null; reason: string | null; bytes: number; evidenceRecords: number | null; schemaVersion: number | null; problem: string | null };
export type BackupReply = { folder: string; everyHours: number; running: boolean; backups: Backup[]; unfinished: string[]; lastScheduledError: string | null };

export const sizeText = (bytes: number): string => bytes < 1_000_000 ? `${Math.max(1, Math.round(bytes / 1000))} kB` : bytes < 1_000_000_000 ? `${(bytes / 1_000_000).toFixed(1)} MB` : `${(bytes / 1_000_000_000).toFixed(1)} GB`;

export const scheduleText = (everyHours: number): string => everyHours > 0
  ? `By time: when the newest one is ${everyHours} hour${everyHours === 1 ? "" : "s"} old (Autonomix:Backup:EveryHours).`
  : "By time: off. Set Autonomix:Backup:EveryHours to turn it on.";

/** What the list can say about a backup. It never says more than that it was fine when it was made: the files are not read again here. */
export const stateText = (b: Backup): { text: string; tone: "ok" | "bad" } =>
  !b.readable ? { text: "cannot be read", tone: "bad" } : b.problem ? { text: "did not pass its check", tone: "bad" } : { text: "passed when made", tone: "ok" };

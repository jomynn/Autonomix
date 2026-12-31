import { useState } from "react";
import { get, post } from "../api";
import { diskWarning, scheduleText, sizeText, stateText, type Backup, type BackupReply } from "../backupText";
import { Err, useAction, useLoad, when } from "../ui";

/** Settings: make a backup now, and see the ones there are. Restoring is done by hand with the app stopped, so there is no button for it. */
export function Backups() {
  const list = useLoad<BackupReply>(() => get("/backup"), []);
  const act = useAction();
  const [made, setMade] = useState<{ backup: Backup; warning: string | null } | null>(null);
  const d = list.data;
  return (
    <>
      <h3>Backup</h3>
      <Err e={act.error ?? list.error} />
      <div className="card">
        <div className="row">
          <button className="btn" disabled={act.busy || d?.running} onClick={() => act.run(async () => { setMade(null); setMade(await post("/backup")); await list.reload(); })}>
            {act.busy || d?.running ? "Backing up…" : "Back up now"}</button>
          <span className="dim">{d && scheduleText(d.everyHours)}</span>
        </div>
        {made && <div className={made.warning ? "bad" : "dim"} role="status">{made.warning ?? `Made ${made.backup.name}.`}</div>}
        {d?.lastScheduledError && <div className="bad">The last backup by time: {d.lastScheduledError}</div>}
        <div className="dim">A backup holds the database with its evidence checkpoint. It does <b>not</b> hold the Owner token, provider keys, saved settings or your repositories. It does hold conversations and code excerpts, so keep it private.
          Old backups are never removed automatically. Copy them to another disk, and check one with <code>--check-backup</code>.</div>
        {d && <div className="mono dim">{d.folder}</div>}
        {d && diskWarning(d.disk) && <div className="callout warn" role="note">{diskWarning(d.disk)}</div>}
        {d && d.backups.length === 0 && <div className="dim">No backup yet.</div>}
        {d && d.backups.length > 0 && (
          <table><thead><tr><th>Backup</th><th>Made</th><th>By</th><th>Size</th><th>Evidence records</th><th>State</th></tr></thead>
            <tbody>{d.backups.map((b) => {
              const s = stateText(b);
              return (
                <tr key={b.name}><td className="mono">{b.name}</td><td className="dim">{b.createdAt ? when(b.createdAt) : "unknown"}</td><td>{b.reason ?? "unknown"}</td><td>{sizeText(b.bytes)}</td>
                  <td>{b.evidenceRecords ?? "unknown"}</td><td><span className={"pill " + s.tone} title={b.problem ?? undefined}>{s.text}</span></td></tr>);
            })}</tbody></table>
        )}
        {d && d.unfinished.length > 0 && <div className="bad">{d.unfinished.length} unfinished folder(s) from a backup that was interrupted: {d.unfinished.join(", ")}. They are not backups; delete them by hand when you like.</div>}
      </div>
    </>
  );
}

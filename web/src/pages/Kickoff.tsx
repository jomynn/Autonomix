import { useEffect, useMemo, useState, type ReactNode } from "react";
import { Skeleton } from "../motion";
import { del, get, getToken, post } from "../api";
import { href, linkClick, navigate, setQuery, type Route } from "../router";
import { Err, useAction, useLoad, useStateChanges, when } from "../ui";

/* Document review before kickoff. A drafter model writes the documents, a reviewer model lists the questions a team needs answered,
   and the platform checks every quoted answer against the documents. Questions only the Owner can answer come to this page. */

type Live = { tick: number; last?: { name: string; payload: any } };

const STATUS_CLASS: Record<string, string> = { Running: "warn", NeedsOwner: "info", Ready: "ok", Approved: "ok", Failed: "bad", Cancelled: "bad" };
const STATUS_TEXT: Record<string, string> = { Running: "Working", NeedsOwner: "Needs you", Ready: "Ready", Approved: "Approved", Failed: "Failed", Cancelled: "Cancelled" };
const PHASE_TEXT: Record<string, string> = { Draft: "Drafting", Review: "Reviewing", Fill: "Filling gaps", OwnerFill: "Writing your answers", Summary: "Summarising", Done: "Done" };
const Q_TEXT: Record<string, string> = { Answered: "Answered", DrafterGap: "Gap", OwnerDecision: "Yours" };
const SOURCE_TEXT: Record<string, string> = { Imported: "imported", Drafted: "drafted", Revised: "revised", OwnerAnswers: "your answers" };

function Status({ s }: { s: string }) {
  return <span className={"pill " + (STATUS_CLASS[s] ?? "info")}>{STATUS_TEXT[s] ?? s}</span>;
}

export function Kickoff({ live, route }: { live: Live; route: Route }) {
  const id = route.sub[0];
  if (id === "new") return <NewReview />;
  if (id) return <ReviewPage id={id} live={live} route={route} />;
  return <ReviewList live={live} />;
}

/* ------------------------------------------------------------------ list */

function Counts({ c }: { c: any }) {
  if (!c || !c.total) return <span className="dim tiny">no questions yet</span>;
  const seg = (n: number, cls: string, label: string) => n > 0 && <i className={"qbar-" + cls} style={{ flex: n }} title={`${n} ${label}`} />;
  return (
    <span className="qcount">
      <span className="qbar" aria-hidden="true">{seg(c.answered + c.ownerAnswered, "ok", "answered")}{seg(c.gaps, "gap", "gaps")}{seg(c.owner, "you", "for you")}</span>
      <span className="tiny">{c.answered + c.ownerAnswered} answered · {c.gaps} gaps · {c.owner} for you</span>
    </span>
  );
}

function ReviewList({ live }: { live: Live }) {
  const changes = useStateChanges(live, 1500);
  const list = useLoad(() => get<any[]>("/kickoff"), [changes]);
  const rows = list.data ?? [];
  return (
    <>
      <div className="row"><h2 className="grow">Kickoff reviews</h2>
        <a className="btn linkbtn-primary" href={href("Kickoff", ["new"])} onClick={linkClick(href("Kickoff", ["new"]))}>+ New review</a></div>
      <p className="dim">Before work starts, the drafter writes or completes the documents and the reviewer lists every question the team needs answered. Each answer is checked against a quote from the documents. Questions only you can decide come back to you.</p>
      <Err e={list.error} />
      {rows.length === 0 && list.data && <div className="card empty">No reviews yet. Start one from a brief or from documents you already have.</div>}
      {rows.length > 0 && (
        <div className="card">
          <table>
            <thead><tr><th>Review</th><th>Status</th><th>Round</th><th>Questions</th><th>Documents</th><th>Updated</th></tr></thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.id}>
                  <td><a href={href("Kickoff", [r.id])} onClick={linkClick(href("Kickoff", [r.id]))}><b>{r.title}</b></a>
                    {r.status === "Running" && <div className="dim tiny">{PHASE_TEXT[r.phase] ?? r.phase}…</div>}
                    {r.error && <div className="tiny bad-text">{r.error}</div>}</td>
                  <td><Status s={r.status} /></td>
                  <td className="mono">{r.round}/{r.maxRounds}</td>
                  <td><Counts c={r.counts} /></td>
                  <td className="mono">{r.documents}</td>
                  <td className="dim tiny">{when(r.updatedAt)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </>
  );
}

/* ------------------------------------------------------------------ new */

type Draft = { name: string; content: string };

function NewReview() {
  const cfg = useLoad(() => get<any>("/kickoff/config"), []);
  const act = useAction();
  const [title, setTitle] = useState("");
  const [brief, setBrief] = useState("");
  const [docs, setDocs] = useState<Draft[]>([]);
  const [drafter, setDrafter] = useState<string | null>(null);
  const [reviewer, setReviewer] = useState<string | null>(null);
  const [rounds, setRounds] = useState<number | null>(null);
  const c = cfg.data;
  const dm = drafter ?? c?.drafterModel ?? "";
  const rm = reviewer ?? c?.reviewerModel ?? "";
  const rr = rounds ?? c?.maxRounds ?? 3;

  const providerOf = (m: string) => (m.startsWith("@") ? m.slice(1).split("/")[0] : null);
  const used = [dm, rm].map(providerOf).filter((p): p is string => !!p);
  const cloud = (c?.providers ?? []).filter((p: any) => p.cloud && used.includes(p.name));
  const missingKey = cloud.filter((p: any) => !p.keySet);
  const unknown = used.filter((u) => !(c?.providers ?? []).some((p: any) => p.name === u));

  const addFiles = async (files: FileList | null) => {
    if (!files) return;
    const read = await Promise.all([...files].map(async (f) => ({ name: f.name, content: await f.text() })));
    setDocs((d) => [...d, ...read]);
  };
  const total = docs.reduce((n, d) => n + d.content.length, 0);

  const start = () => act.run(async () => {
    const r = await post<any>("/kickoff", { title, brief, documents: docs.filter((d) => d.name.trim() || d.content.trim()), drafterModel: dm, reviewerModel: rm, maxRounds: rr });
    navigate(href("Kickoff", [r.id]));
  });

  return (
    <>
      <div className="row"><h2 className="grow">New kickoff review</h2>
        <a href={href("Kickoff")} onClick={linkClick(href("Kickoff"))}>← All reviews</a></div>
      <Err e={act.error ?? cfg.error} />
      {cloud.length > 0 && (
        <div className="banner" role="note">Your brief and documents will be sent to <b>{cloud.map((p: any) => `${p.name} (${p.kind})`).join(" and ")}</b>, outside this machine. Do not include secrets or personal data you are not allowed to share. The models get no tools: they read the text and reply with text.</div>
      )}
      {c && !c.cloudAllowed && cloud.length > 0 && <div className="err">Cloud providers are not allowed for document review. Add <code>"CloudScopes": ["document-review"]</code> to the configuration (Owner decision Q3 amendment), or choose local models.</div>}
      {missingKey.length > 0 && <div className="err">No API key for {missingKey.map((p: any) => p.name).join(", ")}. Add it on <a href={href("Access")} onClick={linkClick(href("Access"))}>Access &amp; keys</a>.</div>}
      {unknown.length > 0 && <div className="err">No provider named {unknown.join(", ")} is configured.</div>}

      <div className="kick-new">
        <div className="card">
          <label className="field"><span>Title</span><input className="wide" value={title} onChange={(e) => setTitle(e.target.value)} placeholder="e.g. Invoice export service" autoFocus /></label>
          <label className="field"><span>Brief <span className="dim tiny">— what the project is, who it is for, what matters. The drafter writes the documents from this. Leave empty to review only your documents.</span></span>
            <textarea rows={8} value={brief} onChange={(e) => setBrief(e.target.value)} placeholder="A few paragraphs are enough." /></label>

          <div className="row gap"><b className="grow">Documents you already have <span className="dim tiny">(optional, Markdown or text)</span></b>
            <label className="btn ghost filebtn">Upload files<input type="file" multiple accept=".md,.markdown,.txt,text/markdown,text/plain" onChange={(e) => { void addFiles(e.target.files); e.target.value = ""; }} /></label>
            <button className="btn ghost" onClick={() => setDocs((d) => [...d, { name: "", content: "" }])}>+ Paste a document</button></div>
          {docs.map((d, i) => (
            <div key={i} className="kick-doc">
              <div className="row"><input placeholder="file name, e.g. requirements.md" value={d.name} onChange={(e) => setDocs((x) => x.map((y, j) => (j === i ? { ...y, name: e.target.value } : y)))} />
                <span className="dim tiny grow">{d.content.length.toLocaleString("en-US")} characters</span>
                <button className="linkbtn" onClick={() => setDocs((x) => x.filter((_, j) => j !== i))}>Remove</button></div>
              <textarea rows={5} className="mono" value={d.content} onChange={(e) => setDocs((x) => x.map((y, j) => (j === i ? { ...y, content: e.target.value } : y)))} placeholder="Paste the document here (for example from ChatGPT)." />
            </div>
          ))}
          {c && total > c.maxTotalChars && <div className="err">Documents are {total.toLocaleString("en-US")} characters; the limit is {c.maxTotalChars.toLocaleString("en-US")}.</div>}
        </div>

        <div className="card kick-side">
          <h3 style={{ marginTop: 0 }}>Models</h3>
          <label className="field"><span>Drafter <span className="dim tiny">writes and completes the documents</span></span><input className="wide mono" value={dm} onChange={(e) => setDrafter(e.target.value)} placeholder="@openai/gpt-5" /></label>
          <label className="field"><span>Reviewer <span className="dim tiny">asks the questions, checks the answers</span></span><input className="wide mono" value={rm} onChange={(e) => setReviewer(e.target.value)} placeholder="@claude/claude-sonnet-5-5" /></label>
          <label className="field"><span>Rounds <span className="dim tiny">review → fill gaps, repeated automatically</span></span>
            <select value={rr} onChange={(e) => setRounds(Number(e.target.value))}>{[1, 2, 3, 4, 5].map((n) => <option key={n} value={n}>{n}</option>)}</select></label>
          <ol className="kick-how dim tiny">
            <li>{brief.trim() ? "The drafter writes the missing documents from your brief." : "Your documents go straight to review."}</li>
            <li>The reviewer lists the questions. Every “answered” needs a quote that is really in the documents.</li>
            <li>Gaps the drafter can close are sent back to it, up to {rr} round{rr > 1 ? "s" : ""}. It never answers your decisions.</li>
            <li>Questions only you can decide come to you. Then the summary is written and you approve it.</li>
          </ol>
          <button className="btn wide-btn" disabled={act.busy || !title.trim() || (!brief.trim() && docs.length === 0) || !dm || !rm} onClick={start}>{act.busy ? "Starting…" : "Start review"}</button>
        </div>
      </div>
    </>
  );
}

/* ------------------------------------------------------------------ one review */

const STAGES = [
  { key: "Draft", label: "Draft", who: "drafter" },
  { key: "Review", label: "Review", who: "reviewer" },
  { key: "Fill", label: "Fill gaps", who: "drafter" },
  { key: "You", label: "Your decisions", who: "you" },
  { key: "Summary", label: "Summary", who: "reviewer" },
  { key: "Approved", label: "Approved", who: "you" },
];

function stageOf(r: any): string {
  if (r.status === "Approved") return "Approved";
  if (r.status === "Ready") return "Approved";
  if (r.status === "NeedsOwner" || r.phase === "OwnerFill") return "You";
  return r.phase === "Done" ? "Approved" : r.phase;
}

function ReviewPage({ id, live, route }: { id: string; live: Live; route: Route }) {
  const changes = useStateChanges(live, 1200);
  const data = useLoad(() => get<any>(`/kickoff/${id}`), [id, changes]);
  const act = useAction();
  const d = data.data;
  const r = d?.review;

  // poll while working, in case an event is missed
  useEffect(() => {
    if (r?.status !== "Running") return;
    const t = setInterval(() => void data.reload(), 4000);
    return () => clearInterval(t);
  }, [r?.status]); // eslint-disable-line react-hooks/exhaustive-deps

  const lastRound = r?.round ?? 0;
  const round = Number(route.query.get("round") ?? lastRound) || lastRound;
  const filter = route.query.get("q") ?? "all";
  const docName = route.query.get("doc") ?? d?.documents?.[0]?.name ?? null;

  if (data.error) return <><BackLink /><Err e={data.error} /></>;
  if (!d) return <><BackLink /><Skeleton lines={3} /></>;

  const doAct = (path: string, confirmText?: string) => act.run(async () => {
    if (confirmText && !confirm(confirmText)) return;
    await post(`/kickoff/${id}/${path}`);
    await data.reload();
  });
  const remove = () => act.run(async () => {
    if (!confirm("Delete this review and all its documents? This cannot be undone.")) return;
    await del(`/kickoff/${id}`);
    navigate(href("Kickoff"));
  });
  const exportMd = () => act.run(async () => {
    const res = await fetch(`/api/kickoff/${id}/export`, { headers: { Authorization: "Bearer " + getToken() } });
    if (!res.ok) throw new Error("export failed: " + res.status);
    const url = URL.createObjectURL(await res.blob());
    const a = document.createElement("a");
    a.href = url; a.download = (r.title as string).toLowerCase().replace(/[^a-z0-9]+/g, "-") + "-kickoff-review.md"; a.click();
    URL.revokeObjectURL(url);
  });

  const current = stageOf(r);
  const qs = (d.questions as any[]).filter((q) => q.round === round);
  const shown = qs.filter((q) => filter === "all" || (filter === "answered" && q.status === "Answered") || (filter === "gaps" && q.status === "DrafterGap") || (filter === "yours" && q.status === "OwnerDecision"));
  const openOwner = (d.questions as any[]).filter((q) => q.round === lastRound && q.status === "OwnerDecision");

  return (
    <>
      <BackLink />
      <div className="row kick-head">
        <h2 className="grow" style={{ margin: 0 }}>{r.title}</h2>
        <Status s={r.status} />
        <span className="dim tiny">round {r.round} of {r.maxRounds} · drafter <code>{r.drafterModel}</code> · reviewer <code>{r.reviewerModel}</code></span>
      </div>

      <ol className="kick-steps" aria-label="Progress">
        {STAGES.filter((s) => s.key !== "Draft" || r.brief).map((s) => {
          const order = STAGES.findIndex((x) => x.key === s.key), at = STAGES.findIndex((x) => x.key === current);
          const state = r.status === "Approved" || order < at ? "done" : order === at ? (r.status === "Failed" ? "failed" : r.status === "Cancelled" ? "stopped" : "now") : "next";
          return <li key={s.key} className={"ks ks-" + state + " who-" + s.who}><span className="ks-dot" />{s.label}
            {state === "now" && r.status === "Running" && <span className="spin" aria-label="working" />}</li>;
        })}
      </ol>

      <Err e={act.error} />
      {r.status === "Failed" && <div className="err">Stopped while {(PHASE_TEXT[r.phase] ?? r.phase).toLowerCase()}: {r.error}</div>}

      <div className="row kick-actions">
        {r.status === "Running" && <span className="dim">{PHASE_TEXT[r.phase] ?? r.phase}… this page updates by itself.</span>}
        <span className="grow" />
        {r.status === "Failed" && <button className="btn" disabled={act.busy} onClick={() => doAct("retry")}>Retry from this step</button>}
        {r.status === "Ready" && <button className="btn ok" disabled={act.busy} onClick={() => doAct("approve", "Approve this review as ready for kickoff? This is recorded in the evidence log.")}>Approve for kickoff</button>}
        {["Running", "NeedsOwner", "Failed", "Ready"].includes(r.status) && <button className="btn ghost" disabled={act.busy} onClick={() => doAct("cancel", "Cancel this review?")}>Cancel</button>}
        <button className="btn ghost" disabled={act.busy || d.documents.length === 0} onClick={exportMd}>Export Markdown</button>
        {r.status !== "Running" && <button className="btn ghost" disabled={act.busy} onClick={remove}>Delete</button>}
      </div>

      {r.status === "NeedsOwner" && <OwnerPanel id={id} questions={openOwner} onDone={() => void data.reload()} />}

      {r.summary && (
        <div className="card kick-summary">
          <Markdown text={r.summary} />
          <div className="dim tiny">Overview and readiness written by the reviewer. The question table below is built by Autonomix from checked answers.</div>
        </div>
      )}

      <div className="kick-grid">
        <Documents id={id} docs={d.documents} selected={docName} />
        <div className="card">
          <div className="row">
            <h3 className="grow" style={{ margin: 0 }}>Questions</h3>
            {d.rounds.length > 1 && (
              <select value={round} onChange={(e) => setQuery({ round: e.target.value === String(lastRound) ? null : e.target.value })} aria-label="Round">
                {d.rounds.map((x: any) => <option key={x.round} value={x.round}>Round {x.round}</option>)}
              </select>
            )}
          </div>
          <RoundTrend rounds={d.rounds} />
          <div className="seg gap" role="tablist">
            {[["all", "All", qs.length], ["answered", "Answered", qs.filter((q) => q.status === "Answered").length], ["gaps", "Gaps", qs.filter((q) => q.status === "DrafterGap").length], ["yours", "Yours", qs.filter((q) => q.status === "OwnerDecision").length]].map(([k, label, n]) => (
              <button key={k as string} role="tab" aria-selected={filter === k} className={filter === k ? "on" : ""} onClick={() => setQuery({ q: k === "all" ? null : (k as string) })}>{label} <span className="dim">{n}</span></button>
            ))}
          </div>
          {qs.length === 0 && <div className="dim gap">{r.status === "Running" ? "The reviewer has not finished the first round yet." : "No questions."}</div>}
          <ul className="qlist">
            {shown.map((q) => (
              <li key={q.id} className={"q q-" + q.status}>
                <div className="row"><span className={"qchip qc-" + q.status}>{Q_TEXT[q.status]}</span><b className="grow">{q.number}. {q.text}</b></div>
                {q.status === "Answered" && <>
                  <div>{q.answer}</div>
                  <blockquote className="quote">“{q.quote}” <a href={href("Kickoff", [id], { doc: q.document, round: route.query.get("round") })} onClick={(e) => { e.preventDefault(); setQuery({ doc: q.document }); }}>{q.document}</a></blockquote>
                </>}
                {q.status === "DrafterGap" && <div className="dim">{q.gap}{q.quoteRejected && <span className="tiny warn-text"> (the reviewer's quote was not found)</span>}</div>}
                {q.status === "OwnerDecision" && (q.ownerAnswer ? <div><span className="dim tiny">Your answer: </span>{q.ownerAnswer}</div> : <div className="dim">{q.gap ?? "Needs your decision."}{q.document && <> · {q.document}</>}</div>)}
              </li>
            ))}
          </ul>
        </div>
      </div>

      <Timeline steps={d.steps} brief={r.brief} />
    </>
  );
}

function BackLink() {
  return <div className="gap" style={{ marginTop: 0, marginBottom: 8 }}><a href={href("Kickoff")} onClick={linkClick(href("Kickoff"))}>← All reviews</a></div>;
}

function RoundTrend({ rounds }: { rounds: any[] }) {
  if (rounds.length < 2) return null;
  return (
    <div className="trend" aria-label="Progress by round">
      {rounds.map((x) => (
        <div key={x.round} className="trend-row"><span className="tiny dim">R{x.round}</span><Counts c={x.counts} /></div>
      ))}
    </div>
  );
}

function OwnerPanel({ id, questions, onDone }: { id: string; questions: any[]; onDone: () => void }) {
  const act = useAction();
  const [answers, setAnswers] = useState<Record<number, string>>(() => Object.fromEntries(questions.map((q) => [q.id, q.ownerAnswer ?? ""])));
  const payload = () => questions.map((q) => ({ questionId: q.id, answer: answers[q.id] ?? "" }));
  const filled = questions.filter((q) => (answers[q.id] ?? "").trim()).length;
  const send = (finish: boolean) => act.run(async () => { await post(`/kickoff/${id}/answers`, { answers: payload(), finish }); onDone(); });
  const summarise = () => act.run(async () => {
    if (!confirm("Write the summary now? Unanswered questions will be listed as open.")) return;
    await post(`/kickoff/${id}/summarise`); onDone();
  });
  return (
    <div className="card owner-panel">
      <h3 style={{ marginTop: 0 }}>Your decisions <span className="dim">({filled} of {questions.length} answered)</span></h3>
      <p className="dim tiny">Only you can answer these. The drafter will write your answers into the documents exactly as given, then the reviewer checks again.</p>
      <Err e={act.error} />
      {questions.map((q) => (
        <label key={q.id} className="field">
          <span><b>{q.number}. {q.text}</b>{q.document && <span className="dim tiny"> · {q.document}</span>}</span>
          <textarea rows={2} value={answers[q.id] ?? ""} onChange={(e) => setAnswers((a) => ({ ...a, [q.id]: e.target.value }))} placeholder="Your answer" />
        </label>
      ))}
      <div className="row">
        <button className="btn" disabled={act.busy || filled === 0} onClick={() => send(true)}>Send answers to the drafter</button>
        <button className="btn ghost" disabled={act.busy} onClick={() => send(false)}>Save for later</button>
        <span className="grow" />
        <button className="btn ghost" disabled={act.busy} onClick={summarise}>Summarise as it is</button>
      </div>
    </div>
  );
}

function Documents({ id, docs, selected }: { id: string; docs: any[]; selected: string | null }) {
  const doc = docs.find((x) => x.name === selected) ?? docs[0];
  const [compare, setCompare] = useState<number | null>(null);
  const [old, setOld] = useState<string | null>(null);
  useEffect(() => { setCompare(null); setOld(null); }, [doc?.name, doc?.version]);
  useEffect(() => {
    if (!doc || compare == null) { setOld(null); return; }
    let live = true;
    get<any>(`/kickoff/${id}/documents/${encodeURIComponent(doc.name)}/${compare}`).then((v) => live && setOld(v.content), () => live && setOld(null));
    return () => { live = false; };
  }, [id, doc?.name, compare]); // eslint-disable-line react-hooks/exhaustive-deps

  if (!doc) return <div className="card"><h3 style={{ marginTop: 0 }}>Documents</h3><div className="dim">No documents yet. The drafter is writing them.</div></div>;
  return (
    <div className="card">
      <h3 style={{ marginTop: 0 }}>Documents</h3>
      <div className="doc-tabs" role="tablist">
        {docs.map((x) => (
          <button key={x.name} role="tab" aria-selected={x.name === doc.name} className={x.name === doc.name ? "on" : ""} onClick={() => setQuery({ doc: x.name })}>
            {x.name}{x.version > 1 && <span className="dim tiny"> v{x.version}</span>}
          </button>
        ))}
      </div>
      <div className="row tiny dim">
        <span className="grow">v{doc.version}, {SOURCE_TEXT[doc.source] ?? doc.source}{doc.round > 0 ? ` after round ${doc.round}` : ""} · {doc.content.length.toLocaleString("en-US")} characters</span>
        {doc.versions.length > 1 && (
          <label>Compare with <select value={compare ?? ""} onChange={(e) => setCompare(e.target.value ? Number(e.target.value) : null)}>
            <option value="">—</option>
            {doc.versions.filter((v: any) => v.version !== doc.version).map((v: any) => <option key={v.version} value={v.version}>v{v.version} ({SOURCE_TEXT[v.source] ?? v.source})</option>)}
          </select></label>
        )}
      </div>
      {old != null ? <Diff a={old} b={doc.content} /> : <pre className="doc-body">{doc.content}</pre>}
    </div>
  );
}

/** Line diff (longest common subsequence). Large documents fall back to showing the new text. */
function Diff({ a, b }: { a: string; b: string }) {
  const rows = useMemo(() => {
    const x = a.split("\n"), y = b.split("\n");
    if (x.length * y.length > 4_000_000) return null;
    const n = x.length, m = y.length;
    const L: Uint16Array[] = Array.from({ length: n + 1 }, () => new Uint16Array(m + 1));
    for (let i = n - 1; i >= 0; i--) for (let j = m - 1; j >= 0; j--) L[i][j] = x[i] === y[j] ? L[i + 1][j + 1] + 1 : Math.max(L[i + 1][j], L[i][j + 1]);
    const out: { t: " " | "+" | "-"; s: string }[] = [];
    let i = 0, j = 0;
    while (i < n && j < m) {
      if (x[i] === y[j]) { out.push({ t: " ", s: x[i] }); i++; j++; }
      else if (L[i + 1][j] >= L[i][j + 1]) out.push({ t: "-", s: x[i++] });
      else out.push({ t: "+", s: y[j++] });
    }
    while (i < n) out.push({ t: "-", s: x[i++] });
    while (j < m) out.push({ t: "+", s: y[j++] });
    return out;
  }, [a, b]);
  if (!rows) return <pre className="doc-body">{b}</pre>;
  const added = rows.filter((r) => r.t === "+").length, removed = rows.filter((r) => r.t === "-").length;
  return (
    <>
      <div className="tiny"><span className="add-text">+{added}</span> <span className="del-text">−{removed}</span> lines</div>
      <pre className="doc-body diff">{rows.map((r, k) => <div key={k} className={r.t === "+" ? "add" : r.t === "-" ? "del" : "same"}>{r.t} {r.s}</div>)}</pre>
    </>
  );
}

function Timeline({ steps, brief }: { steps: any[]; brief: string }) {
  if (steps.length === 0) return null;
  const dur = (s: any) => (s.finishedAt ? Math.max(1, Math.round((new Date(s.finishedAt).getTime() - new Date(s.startedAt).getTime()) / 1000)) + " s" : "…");
  return (
    <details className="card kick-timeline">
      <summary><b>Steps</b> <span className="dim tiny">{steps.length} model call{steps.length > 1 ? "s" : ""}</span></summary>
      {brief && <details className="gap"><summary className="dim tiny">Brief</summary><pre>{brief}</pre></details>}
      <table className="gap">
        <thead><tr><th>Round</th><th>Step</th><th>Model</th><th>Time</th><th>Result</th></tr></thead>
        <tbody>
          {steps.map((s, i) => (
            <tr key={i}><td className="mono">{s.round}</td><td>{PHASE_TEXT[s.phase] ?? s.phase}</td><td className="mono tiny">{s.model}</td><td className="mono">{dur(s)}</td>
              <td className={s.ok === false ? "bad-text" : ""}>{s.outcome || (s.finishedAt ? "" : "running…")}</td></tr>
          ))}
        </tbody>
      </table>
    </details>
  );
}

/** A small, safe Markdown renderer for the summary: headings, lists, bold and paragraphs. No HTML is ever injected. */
function Markdown({ text }: { text: string }) {
  const inline = (s: string) => s.split(/(\*\*[^*]+\*\*|`[^`]+`)/g).map((p, i) =>
    p.startsWith("**") && p.endsWith("**") ? <b key={i}>{p.slice(2, -2)}</b> : p.startsWith("`") && p.endsWith("`") ? <code key={i}>{p.slice(1, -1)}</code> : p);
  const blocks: ReactNode[] = [];
  let list: string[] = [];
  const flush = () => { if (list.length) blocks.push(<ul key={blocks.length}>{list.map((l, i) => <li key={i}>{inline(l)}</li>)}</ul>); list = []; };
  for (const raw of text.split("\n")) {
    const line = raw.trimEnd();
    const h = /^(#{1,4})\s+(.*)$/.exec(line);
    const li = /^\s*(?:[-*+]|\d+\.)\s+(.*)$/.exec(line);
    if (li) { list.push(li[1]); continue; }
    flush();
    if (h) blocks.push(h[1].length <= 2 ? <h3 key={blocks.length} className="md-h">{inline(h[2])}</h3> : <h4 key={blocks.length}>{inline(h[2])}</h4>);
    else if (line.trim()) blocks.push(<p key={blocks.length}>{inline(line)}</p>);
  }
  flush();
  return <div className="md">{blocks}</div>;
}

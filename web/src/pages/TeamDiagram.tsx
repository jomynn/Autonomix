import { useModelColour } from "./Teams";

/* A diagram of how a team runs, drawn only from real configuration: each agent's model, granted tools and run profiles, the
   data it can reach, and the fixed platform steps. Nothing here is decorative: if an agent cannot do something, it is not drawn. */

const KIND: Record<string, { icon: string; word: string }> = {
  Read: { icon: "📖", word: "read" }, Write: { icon: "✏️", word: "write" }, Execute: { icon: "▶", word: "run" },
  Review: { icon: "✓", word: "verdict" }, Delegate: { icon: "↗", word: "hand off" },
};

type Props = {
  team: { name?: string; developerAgentId: string; reviewerAgentIds: string[] };
  agents: any[];
  tools: { name: string; kind: string }[];
  profiles: { id: string; image?: string; memoryMb?: number; cpus?: number; timeoutSeconds?: number }[];
};

function ToolBox({ agent, tools }: { agent: any; tools: Props["tools"] }) {
  const granted: string[] = agent?.grants?.tools ?? [];
  const approval: string[] = agent?.grants?.approvalRequired ?? [];
  const kindOf = (t: string) => tools.find((x) => x.name === t)?.kind ?? "Read";
  const groups = Object.keys(KIND).map((k) => ({ k, list: granted.filter((t) => kindOf(t) === k) })).filter((g) => g.list.length);
  return (
    <div className="dg-box tools">
      <div className="dg-label">🛠 Tools</div>
      {groups.length === 0 && <span className="dim">none granted</span>}
      {groups.map((g) => (
        <div key={g.k} className="dg-tools-row"><span className={"dg-kind k-" + g.k}>{KIND[g.k].icon} {KIND[g.k].word}</span>
          {g.list.map((t) => <code key={t} className={approval.includes(t) ? "needs" : ""} title={approval.includes(t) ? "needs your approval each time" : undefined}>{t}{approval.includes(t) && " ✋"}</code>)}</div>
      ))}
    </div>
  );
}

export function TeamDiagram({ team, agents, tools, profiles }: Props) {
  const colour = useModelColour(agents);
  const by = (id: string) => agents.find((a) => a.id === id);
  const dev = by(team.developerAgentId);
  const devProfiles: string[] = dev?.grants?.runProfiles ?? [];
  const stage = (key: string, role: "dev" | "ver" | "rev", top: React.ReactNode, node: React.ReactNode, tools: React.ReactNode, data: React.ReactNode) => (
    <div className={"dg-stage " + role} key={key}>
      <div className="dg-top">{top}</div><span className="dg-v" />
      <div className="dg-node">{node}</div><span className="dg-v" />
      {tools}{tools && <span className="dg-v" />}
      <div className="dg-box data"><div className="dg-label">🗂 Data it can reach</div>{data}</div>
    </div>
  );
  const model = (a: any) => (
    <div className="dg-box model"><div className="dg-label">🧠 Model</div><span className="ac-model"><i style={{ background: colour(a?.model) }} />{a?.model ?? "?"}</span>
      <div className="dim tiny">{String(a?.model ?? "").startsWith("@") ? "provider: " + String(a.model).slice(1).split("/")[0] : "local (Ollama)"}</div></div>
  );
  const agentNode = (a: any, role: string) => (
    <><div className="dg-role">{role}</div><div className="fn-agent"><span className="ac-avatar" style={{ background: colour(a?.model) }}>{(a?.name ?? "?").charAt(0).toUpperCase()}</span><b>{a?.name ?? "missing agent"}</b></div>
      <div className="dim tiny">up to {a?.maxIterations ?? "?"} turns · {a?.maxToolCalls ?? "?"} tool calls · {Math.round((a?.maxDurationSeconds ?? 0) / 60)} min</div></>
  );

  return (
    <div className="dg" aria-label={`How team ${team.name ?? ""} runs`}>
      <div className="dg-you">
        <div className="dg-you-head">👤<b>You</b></div>
        <div className="dg-io in"><span>Work item</span><span className="dim tiny">title, prompt, folders it may write</span><i className="dg-arrow right" /></div>
        <div className="grow" />
        <div className="dg-io out"><i className="dg-arrow left" /><span>Your decision</span><span className="dim tiny">accept or reject; you merge by hand</span></div>
      </div>

      <div className="dg-panel">
        <div className="dg-flow">
          {stage("dev", "dev", model(dev), agentNode(dev, "Developer"), <ToolBox agent={dev} tools={tools} />,
            <><div>Project repository, in its <b>own git worktree</b> and branch</div><div className="dim tiny">writes only inside the folders the work item allows; nothing is committed, pushed or merged</div>
              {devProfiles.length > 0 && <div className="dim tiny">may run: {devProfiles.join(", ")}</div>}</>)}
          <span className="dg-h" />
          {stage("ver", "ver", <div className="dg-box locked"><div className="dg-label">🔒 Platform step</div><span className="dim tiny">not an agent; cannot be removed or skipped</span></div>,
            <><div className="dg-role">Verify</div><b>Platform runs the tests</b><div className="dim tiny">the project's verify profile</div></>, null,
            <><div>A <b>copy</b> of the worktree, read-only</div><div className="dim tiny">container: no network, read-only file system, memory/CPU/process limits{profiles[0] ? `, e.g. ${profiles[0].id}: ${profiles[0].memoryMb ?? "?"} MB, ${profiles[0].cpus ?? "?"} CPU, ${profiles[0].timeoutSeconds ?? "?"} s` : ""}</div></>)}
          {team.reviewerAgentIds.map((id, i) => {
            const r = by(id);
            return [
              <span className="dg-h" key={"h" + id} />,
              stage(id, "rev", model(r), agentNode(r, `Reviewer ${i + 1} of ${team.reviewerAgentIds.length}`), <ToolBox agent={r} tools={tools} />,
                <><div>The same worktree, <b>read-only</b></div><div className="dim tiny">the diff and the platform's test report; not the other reviewers' opinions</div></>),
            ];
          })}
        </div>
        <div className="dg-return"><i className="dg-arrow left" /><span>Back to you: the diff, the test report and every review. A "revise" from any reviewer stops the chain.</span></div>
      </div>
    </div>
  );
}

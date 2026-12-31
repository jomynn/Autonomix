// The shapes of the NEXORA Map's GET routes.

export type NodeType = "Module" | "Feature" | "SubFeature" | "SubFeatureItem" | "Task" | "Unrecognized";
export type Completion = "VerifiedMerge" | "OwnerAttested" | "Unresolved";

export type TaskCounts = { total: number; verified: number; attested: number; unresolved: number; running: number; failed: number; deferred: number; complete: boolean };
export type CompletionRecord = { method: Completion; commit: string | null; at: string | null; workItemId: string };
export type OpenWorkItem = { id: string; title: string; status: string; decision: string | null; testsPassed: boolean | null };
export type Prerequisite = { id: string; name: string; status: string; completion: Completion | null };

export type MapNode = {
  id: string; parentId: string | null; type: NodeType; name: string; priority: number; deferred: boolean; status: string;
  canStart: boolean; reason: string; waitingOn: Prerequisite[]; blockerCount: number; openBlockers: number;
  completionState: Completion | null; completion: CompletionRecord | null; unlockEligible: boolean; failed: boolean | null;
  taskCounts: TaskCounts | null; openWorkItem: OpenWorkItem | null; problems: string[];
};
export type Dependency = { id: string; predecessorId: string; successorId: string };
export type MapView = {
  asOf: { serverTime: string; lastEvidenceId: number };
  project: { id: string; name: string; currentBaseBranch: string };
  countsComplete: boolean; nodes: MapNode[]; dependencies: Dependency[];
};

export type Blocker = {
  id: string; nodeId: string; nodeName: string; category: string; severity: string; status: string; description: string;
  resolutionCriteria: string; resolutionNote: string | null; createdAt: string; resolvedAt: string | null; evidenceIds: number[];
};
export type AgentTask = { id: string; kind: string; status: string; agentName: string; models: { provider: string; model: string }[]; askedModel: string | null; modelRecorded: boolean; createdAt: string; finishedAt: string | null };
export type WorkItem = {
  id: string; title: string; status: string; decision: string | null; testsPassed: boolean | null; completion: CompletionRecord | null;
  createdAt: string; updatedAt: string; agentTasks: AgentTask[];
};
export type NodeDetail = {
  node: { id: string; name: string; description: string; type: NodeType; createdAt: string; updatedAt: string };
  blockers: Blocker[]; workItems: WorkItem[]; next: string | null; unreadableWorkItems: string[];
};

export type Anchor = "Chain" | "Table" | "Cited";
export type EvidenceTie = { id: number; kind: string; type: string; at: string; hash: string; taskId: string | null; nodeId: string; via: string; anchor: Anchor };
export type EvidencePage = { records: EvidenceTie[]; unresolved: { reason: string; subjectId: number }[]; next: number | null };
export type Impact = { direct: string[]; downstream: string[]; cannotFinish: string[]; wouldUnlock: string[] };

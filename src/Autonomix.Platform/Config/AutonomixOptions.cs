namespace Autonomix.Platform.Config;

/// <summary>Owner-controlled configuration. Agents can read the effective values but never change them.</summary>
public sealed class AutonomixOptions
{
    public const string Section = "Autonomix";

    /// <summary>Database, workspaces, worktrees, run snapshots, API token. Never mounted into a container.</summary>
    public string DataDir { get; set; } = "";

    /// <summary>
    /// Force the evidence checkpoint to the disk after every record. A checkpoint that lags behind the log after a power loss is allowed;
    /// one that is ahead of it would read as removed records, so leave this on unless the cost matters more than that.
    /// </summary>
    public bool EvidenceCheckpointFlush { get; set; } = true;

    /// <summary>Set by the export and verify commands: the database is opened read-only and nothing is created.</summary>
    public bool InspectOnly { get; set; }

    public OllamaOptions Ollama { get; set; } = new();

    /// <summary>Extra model providers, addressed in an agent's model as "@name/model". Ollama stays the default.</summary>
    public List<ProviderConfig> Providers { get; set; } = new();

    /// <summary>Master switch for cloud providers. Off unless the Owner turns it on in configuration.</summary>
    public bool AllowCloud { get; set; }

    /// <summary>
    /// Narrow exceptions to <see cref="AllowCloud"/>: purposes for which a cloud provider may be used while the master switch stays off.
    /// The only purpose is <see cref="CloudPurpose.DocumentReview"/> (Owner decision Q3 amendment). A purpose is set by platform code
    /// for a specific feature; agent runs, chat, developer and code-review tasks never carry one, so they stay local.
    /// </summary>
    public List<string> CloudScopes { get; set; } = new();

    public DocumentReviewOptions DocumentReview { get; set; } = new();

    /// <summary>
    /// Lets the API listen on all addresses, but only inside a container (DOTNET_RUNNING_IN_CONTAINER=true). The container's published port
    /// must be bound to the host's loopback address. Outside a container this setting has no effect and startup still refuses non-loopback addresses.
    /// </summary>
    public bool ContainerListen { get; set; }

    /// <summary>Repositories may only be registered below one of these folders (disposable areas).</summary>
    public List<string> AllowedRepositoryRoots { get; set; } = new();

    /// <summary>Where disposable clones of source repositories are made, and how. Owner-managed (see <see cref="OwnerConfigService"/>).</summary>
    public WorkspaceOptions Workspace { get; set; } = new();

    public List<RunProfile> RunProfiles { get; set; } = new();

    public EngineOptions Engine { get; set; } = new();

    /// <summary>Tools from MCP servers. Off unless the Owner turns it on in configuration.</summary>
    public McpOptions Mcp { get; set; } = new();

    /// <summary>Long-term memory: each agent's own wiki of markdown pages. Off unless the Owner turns it on in configuration.</summary>
    public WikiOptions Wiki { get; set; } = new();

    /// <summary>Lets local MCP clients (a Roblox Studio plugin, Claude Desktop, scripts) call Owner-published agents. Off unless the Owner turns it on.</summary>
    public McpGatewayOptions McpGateway { get; set; } = new();

    /// <summary>The local audit a work item must pass, on its current diff, before the Owner can accept it.</summary>
    public AuditOptions Audit { get; set; } = new();

    public ReviewOptions Review { get; set; } = new();

    public BackupOptions Backup { get; set; } = new();
}

public sealed class WorkspaceOptions
{
    public const string DisposableClone = "DisposableClone";
    public const string ControlledDevelopment = "ControlledDevelopment";
    public static readonly string[] Strategies = [DisposableClone];
    public static readonly string[] ExecutionModes = [ControlledDevelopment];

    /// <summary>Folder in which disposable clones are made. Must be inside (or be) one of <see cref="AutonomixOptions.AllowedRepositoryRoots"/>. Empty: the first allowed root.</summary>
    public string DefaultRoot { get; set; } = "";
    /// <summary>The only strategy built is "DisposableClone": a separate clone, never the source repository itself.</summary>
    public string Strategy { get; set; } = DisposableClone;
    /// <summary>The only mode built is "ControlledDevelopment": worktree-confined writes, platform-run verification, Owner approval.</summary>
    public string ExecutionMode { get; set; } = ControlledDevelopment;
}

public sealed class McpGatewayOptions
{
    /// <summary>Master switch. Off: POST /mcp answers 404 and nothing can be published.</summary>
    public bool Enabled { get; set; }
    public int MaxPublished { get; set; } = 20;
    /// <summary>Calls one access token may make per minute (initialize and tools/list included). Over it: HTTP 429.</summary>
    public int CallsPerMinutePerToken { get; set; } = 30;
    /// <summary>Model calls running at once across all clients, so a game in a loop cannot starve the local model. Extra calls wait, then fail.</summary>
    public int MaxConcurrentCalls { get; set; } = 2;
    public int CallTimeoutSeconds { get; set; } = 60;
    public int MaxRequestBytes { get; set; } = 65_536;
    public int MaxOutputChars { get; set; } = 8_000;
}

public sealed class BackupOptions
{
    /// <summary>Where backups are written: an absolute path, best on another disk. Empty: <c>backups</c> in the data folder.</summary>
    public string Folder { get; set; } = "";
    /// <summary>Make a backup when the newest one is this many hours old. 0 (default): only when the Owner asks. Old backups are never removed.</summary>
    public int EveryHours { get; set; }
}

public sealed class ReviewOptions
{
    /// <summary>
    /// When true (default), an agent with the Reviewer role runs on a local model only, fallbacks included. False lets it use a cloud
    /// provider, which still needs <see cref="AutonomixOptions.AllowCloud"/>. The audit's model is always local.
    /// </summary>
    public bool RequireLocalModel { get; set; } = true;
}

public sealed class AuditOptions
{
    /// <summary>When true (default), accepting a work item needs a passed audit of the exact diff in the worktree now.</summary>
    public bool Required { get; set; } = true;
    /// <summary>Model for the security review. Empty: Ollama's default model. It must be local: cloud models and cloud fallbacks are refused.</summary>
    public string Model { get; set; } = "";
    /// <summary>The diff given to the model is cut at this many characters; a cut diff is reported and fails the review.</summary>
    public int MaxDiffChars { get; set; } = 60_000;
    public int TimeoutSeconds { get; set; } = 300;
}

public sealed class WikiOptions
{
    /// <summary>Master switch. Off: the wiki tools are not offered or run, no index is put in prompts, and the wiki endpoints refuse.</summary>
    public bool Enabled { get; set; }
    /// <summary>Budget for one agent's whole wiki: title, summary and content of every page, in characters (about 100k tokens).</summary>
    public int MaxTotalChars { get; set; } = 400_000;
    public int MaxPageChars { get; set; } = 40_000;
    public int MaxPages { get; set; } = 400;
    /// <summary>The page index put in the agent's prompt is cut at this many characters; the agent can still search the rest.</summary>
    public int MaxIndexChars { get; set; } = 6_000;
    /// <summary>Earlier versions kept per page so the Owner can see what changed and restore one.</summary>
    public int KeepRevisions { get; set; } = 10;
}

public sealed class McpOptions
{
    /// <summary>Master switch. Off: no MCP tool is listed, granted or run, and the MCP endpoints refuse every request.</summary>
    public bool Enabled { get; set; }
    public int MaxServers { get; set; } = 20;
    /// <summary>A server container with no call for this long is stopped; the next call starts it again.</summary>
    public int IdleStopSeconds { get; set; } = 600;
    /// <summary>Time allowed to start a server and read its tool list, separate from each tool's own call limit.</summary>
    public int StartTimeoutSeconds { get; set; } = 30;
}

/// <summary>Purposes a model call can carry. Set only by platform code, never by an agent.</summary>
public static class CloudPurpose
{
    public const string DocumentReview = "document-review";
    public static readonly string[] All = [DocumentReview];
}

/// <summary>Defaults and limits for document review before kickoff.</summary>
public sealed class DocumentReviewOptions
{
    /// <summary>Model that drafts and revises the documents, for example "@openai/gpt-5".</summary>
    public string DrafterModel { get; set; } = "";
    /// <summary>Model that reviews the documents and writes the question list, for example "@claude/claude-sonnet-5-5".</summary>
    public string ReviewerModel { get; set; } = "";
    public int MaxRounds { get; set; } = 3;
    public int MaxDocuments { get; set; } = 20;
    public int MaxDocumentChars { get; set; } = 60_000;
    public int MaxTotalChars { get; set; } = 200_000;
}

public sealed class OllamaOptions
{
    /// <summary>Must be a loopback address; anything else is refused at startup.</summary>
    public string BaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string DefaultModel { get; set; } = "qwen2.5:7b";
    public int NumCtx { get; set; } = 8192;
    public string KeepAlive { get; set; } = "10m";
}

public sealed class EngineOptions
{
    /// <summary>Tasks that may run at once. MVP: 1.</summary>
    public int Concurrency { get; set; } = 1;
    public int ApprovalTimeoutSeconds { get; set; } = 600;
    public int MaxToolOutputChars { get; set; } = 12_000;
    public int MaxHistoryChars { get; set; } = 24_000;
}

/// <summary>
/// A command an agent may ask for by id. The argument list is fixed by the Owner here;
/// the agent supplies no argument, so it cannot influence what runs.
/// </summary>
public sealed class RunProfile
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Local image reference. It is never pulled at run time.</summary>
    public string Image { get; set; } = "";
    /// <summary>If set, the image id must match exactly or the run is refused.</summary>
    public string ImageId { get; set; } = "";
    public List<string> Command { get; set; } = new();
    public int TimeoutSeconds { get; set; } = 120;
    public int MemoryMb { get; set; } = 512;
    public double Cpus { get; set; } = 1.0;
    public int PidsLimit { get; set; } = 128;
    /// <summary>Only "none" is supported in the MVP.</summary>
    public string Network { get; set; } = "none";
    public bool RequiresApproval { get; set; }
    /// <summary>Fixed environment inside the container. Host variables are never forwarded.</summary>
    public Dictionary<string, string> Env { get; set; } = new();
}

/// <summary>An OpenAI-compatible chat endpoint (LM Studio, vLLM, llama.cpp server, OpenAI and similar).</summary>
public sealed class ProviderConfig
{
    public string Name { get; set; } = "";
    /// <summary>"openai" (default: OpenAI-style chat completions), "anthropic" or "gemini".</summary>
    public string Kind { get; set; } = "openai";
    /// <summary>Empty means the vendor's address for the anthropic and gemini kinds. Required for openai.</summary>
    public string BaseUrl { get; set; } = "";
    /// <summary>Name of the environment variable that holds the API key. The key itself is never stored in configuration.</summary>
    public string ApiKeyEnv { get; set; } = "";
    /// <summary>True for hosted services. Cloud providers also need <see cref="AutonomixOptions.AllowCloud"/>.</summary>
    public bool Cloud { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Optional "@provider/model" to use when this provider is unreachable, rate-limited or erroring. It passes the same policy.</summary>
    public string Fallback { get; set; } = "";
    /// <summary>Output limit per reply for the anthropic kind (which requires one). Must be positive and within what the model allows (4096 fits all Claude models). A reply that reaches it is reported as an error, not used.</summary>
    public int MaxOutputTokens { get; set; } = 4096;
    /// <summary>For the openai kind: do not send "temperature". Reasoning models (for example gpt-5) accept only their default.</summary>
    public bool OmitTemperature { get; set; }
}

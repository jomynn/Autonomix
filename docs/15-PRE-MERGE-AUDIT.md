# Local audit before merge

Autonomix runs a local audit on a work item before the Owner can accept it. It happens after verification and review, and runs entirely on this machine: no cloud model, no network lookups. The Owner approved this on 2026-12-02.

Accepting needs a **passed audit of the diff that is in the worktree now**. The audit records the hash of the diff it read. If anything in the worktree changes afterwards, Accept is refused until the audit is run again. Rejecting never needs an audit.

To turn the requirement off, set `Autonomix:Audit:Required=false`. The audit can still be run; it just stops blocking Accept.

## Run it

You can run it once the work item is **Ready for Owner**, in either of two ways:

- In **Work → Developer**, open the work item and press **Run local audit**.
- `POST /api/work-items/{id}/audit`, with the Owner token or an access token with the `work-items:run` scope.

## The checks

| Check | Fails when | Warns when |
|---|---|---|
| **tests** | Platform verification has not passed on this exact diff. Verification is not re-run here. | |
| **secrets** | An added line matches one of these: a private key block, an AWS key, a GitHub, Slack, `sk-…` or Google API key, an Autonomix access token, or a Roblox session cookie. Also fails if the diff is too large to scan completely. | An added line looks like `password = "…"`, `token: "…"` and similar. Check by eye. |
| **dependencies** | | A dependency manifest changed. This includes `package.json`, lock files, `*.csproj`, `requirements*.txt`, `pyproject.toml`, `go.mod`, `Cargo.toml`, `Gemfile`, and the Roblox files `wally.toml`, `rokit.toml`, `aftman.toml` and `foreman.toml`. The warning lists the added lines. |
| **security review** | The local model's verdict is `fail`. Also fails if it reports a `high` or `critical` finding, gives no readable JSON verdict, times out, the diff is larger than `MaxDiffChars`, or the audit model is not local. | The model passes but lists minor findings. |

How far to trust each check:

- **Secret scan.** It reads added lines only, so removing a secret does not block. The matched text is never stored or shown, only the file, line and rule.
- **Dependency check.** It does **not** say whether a package is vulnerable, because there is no offline vulnerability database. It makes sure you see every new or upgraded package before you accept.
- **Security review.** The model's `pass` is a claim, not proof: the diff it reads can contain text aimed at talking it round. That is why its verdict can only block. Nothing passes on its word alone, and unreadable output counts as a failure. In a live test, `qwen2.5:7b` failed a diff that added command injection, even though the diff said it was "pre-approved". That is one sample.

## Settings

These are in `Autonomix:Audit`.

| Setting | Default | |
|---|---|---|
| `Required` | `true` | Accept needs a passed audit of the current diff. |
| `Model` | empty (Ollama's `DefaultModel`) | Must be local. Cloud providers, `:cloud` models and cloud fallbacks are refused. |
| `MaxDiffChars` | 60000 | Larger diffs fail the review. Split the work item. |
| `TimeoutSeconds` | 300 | |

## What is recorded

Each run adds one evidence record of type `audit_passed` or `audit_failed`, holding the diff hash, the provider and model that answered, who asked for it (`requestedBy`) and each check's status. The full report is on the work item (`auditJson`). **Governance → Access → Activity** lists audits next to access-token use, and **Governance → Audit** shows every audit with its checks. An access token with the `audit:read` scope lets someone else read them and nothing more.

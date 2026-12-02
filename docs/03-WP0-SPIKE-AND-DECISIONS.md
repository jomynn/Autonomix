# WP0: Local model spike and recorded Owner decisions

## Owner decisions (verbatim summary of the 2026-11-30 reply)

Q1 no Local Agent OS implementation exists; use the specification as the concept. Q2 .NET 10 and React. Q3 Ollama and local models only; any cloud provider needs a separate decision. Q4 LADCP is a reference only and must not be run unattended or trusted as a security boundary. Q5 preserve LADCP completely, secure backup first, no reset, prune, delete or overwrite. Q6 agent commands and test code run in a non-privileged container with no Docker socket, no host credentials and no unrestricted host filesystem; containerisation is not treated as sufficient on its own. Q7 reviewer has enforced read-only access, cannot run arbitrary commands, cannot approve its own actions; no isolation claims beyond what is implemented and verified. Q8 approved MVP scope. Q9 agent may create work branches and commit in the approved repository; no push, no merge, no force or destructive Git, no branch deletion. Q10 first developer run and security validation use a disposable repository only.

**Q3 amendment (2026-12-02, Owner):** cloud models are allowed **only for document review before kickoff** (`CloudScopes: ["document-review"]`),
with OpenAI as the drafter and Anthropic as the reviewer and the keys stored on Access & keys. `AllowCloud` stays off: agents, chat, developer and
code-review runs remain local (Ollama). Questions that need a business decision are answered by the Owner, never filled in by a model.

## Backup (executed, verified)

`/Volumes/External/Backups/LADCP-20261130/ladcp-backup.sparseimage`: AES-256 encrypted image. It holds the whole LADCP folder (including `.env`, `data/` and all worktree files) and a copy of the ThaiLabHub.LIMS `.git` directory that the worktrees depend on. SHA-256 manifests of source and copy were compared: 47,917 LADCP entries and 4,637 Git entries are identical. A wrong passphrase is refused. The passphrase is in the macOS login Keychain (service `autonomix-ladcp-backup-20261130`). The image is flagged immutable (`chflags uchg`). Limit: any process running as the same macOS user can read the Keychain item, so this protects against containers, other users and accidental disclosure, not against hostile host processes of this user.

## Tool-calling spike (executed)

`spikes/ollama-toolcall/spike.py`, 3 trials per model, temperature 0, `num_ctx` 8192, in-memory tools only. "single" is one correct native `read_file` call. "fix" is repairing a bug in a file within 8 turns.

| Model | single | fix | Result |
|---|---|---|---|
| qwen2.5:14b | 3/3 | 3/3 | GO |
| qwen2.5:7b | 3/3 | 3/3 | GO |
| qwen2.5-coder:7b | 0/3 | 0/3 | NO-GO (no native tool calls) |
| llama3.2:3b | 3/3 | 0/3 | NO-GO |

Default model: `qwen2.5:7b` (faster on this 16 GB machine); `qwen2.5:14b` selectable. The test is a trivial one-line bug, so it shows that the tool-call format works, not that the models handle real engineering tasks.

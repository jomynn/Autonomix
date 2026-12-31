# Audit bundle

An audit bundle is one JSON file about one node of the NEXORA Map and everything under it. Someone who has only the file and the program can check it: no database, no data folder, no network.

## Make one

- **NEXORA Map**, select a node, press **Export for audit**. The page only reads.
- Or `GET /api/nodes/{id}/export`, with the Owner token or an access token that has the `audit:read` scope. A `read` token gets `403`.

Nothing is exported (`409` with the reason) while

- the evidence check fails, or the checkpoint cannot be used or is behind the log;
- a stored result (verification, review, audit, decision, completion) does not match its evidence record;
- a work item under the node, or a stored result of one, cannot be read, or the range is larger than 50,000 records or 64 million characters.

## Check one

```sh
dotnet Autonomix.Api.dll --verify-bundle audit-bundle-fix-add-01234567.json
dotnet Autonomix.Api.dll --verify-bundle audit-bundle-fix-add-01234567.json --checkpoint kept-checkpoint.json
```

`kept-checkpoint.json` is a file that `--export-checkpoint` wrote earlier and that was kept where the machine that makes the bundles cannot change it.

| Exit code | Means |
|---|---|
| 0 | Passed. Every record matches its hash, the chain ends at the checkpoint in the file, and each result shown matches its record. |
| 1 | Failed: something was changed, removed, reordered or cut off, or the kept checkpoint does not match. |
| 2 | Not carried out, or **not fully checked**: the file cannot be opened, is not a bundle, has an unknown version, holds a record whose text was masked, or the kept checkpoint lies outside the bundle's range. This is not a pass. |

## What is in it (format `autonomix.audit-bundle`, version 1)

| Part | Holds |
|---|---|
| `format`, `version`, `exportedAt` | A reader refuses a version it does not know. |
| `node` | Id, project id, type and name. |
| `workItems[]` | For each work item: the diff hashes that were verified, reviewed, audited and accepted; the verification result; each review; the audit; the Owner's decision; the completion. |
| `chain` | Every evidence record from the node's first one to the checkpoint, without a gap, and which of them belong to the node (`nodeRecords`). |
| `checkpoint` | The evidence checkpoint at the time of the export (id, hash, count). |
| `contentSha256` | A hash over everything else, which finds an edit in a field no record holds, such as a title. |

The diff itself, prompts, test output and repository paths are not in it.

## Limits

- **A bundle that was made again as a whole is found only with a kept checkpoint.** Someone who changes a record and then computes every hash, the checkpoint and `contentSha256` again gets a file that agrees with itself. Export a checkpoint regularly and keep it elsewhere.
- A kept checkpoint covers the records up to its own. Records after it agree only with the file. The command says so.
- **Records about other work are in the file.** The Map says so and asks before it exports. Every record between the node's first one and the checkpoint is included. Leaving one out, or giving only its hash, would let someone change an earlier record without the checkpoint showing it. Give a bundle only to someone who may read the log of that period.
- **Masked records.** Text that looks like a credential, the Owner token, an access token or an absolute path of this machine is masked. The record then no longer gives its hash: it is marked `withheld`, the command names it, and the bundle does not pass. The records before it are no longer tied to the checkpoint either. Masking works by pattern and by the folders the app knows, so read a bundle before you give it to someone.
- The chain shows that records were not changed after they were written. It does not show that what an agent or a model said is true. A review and a model's audit verdict are claims.
- Fields that no record holds (title, node name, summaries of audit checks, changed file lists, exit code) are covered only by `contentSha256`.
- `nodeRecords` and the list of work items are the exporter's statement of what belongs to the node. The checks show that what is listed is recorded, not that nothing was left out of the lists.

# Agent wiki (long-term memory)

Off by default. Needs an Owner decision before it is turned on anywhere that matters.

## What changes

Before this, an agent's only memory is the conversation of its current session: earlier tasks in the session add their user and assistant messages, cut to `Engine.MaxHistoryChars` (24,000 characters). Nothing carries over to a new session.

The agent wiki adds long-term memory, kept per agent, in the style of an "LLM wiki": instead of retrieving chunks of old chats, the agent keeps a small set of markdown pages that it writes and rewrites itself.

- Each agent has its own wiki: pages with a path (`projects/autonomix`), a one-line title, a one-line summary and markdown content.
- At the start of every model turn, the agent's system prompt gets a short **index**: how much of the budget is used, and one line per page (path, title, summary), cut at `Wiki.MaxIndexChars`. Page content is not in the prompt; the agent reads what it needs.
- Three tools:

| Tool | Kind | What it does |
|---|---|---|
| `wiki_read` | Read | Reads one page, in parts of about 10,000 characters for long pages (`offset`). |
| `wiki_search` | Read | Literal, case-insensitive search over the agent's titles, summaries and content. Up to 30 hits. |
| `wiki_write` | Memory | Creates a page, or replaces one. Replacing needs `base_version` (the version the agent read), so a blind overwrite is refused. |

- The **budget** is `Wiki.MaxTotalChars`, 400,000 characters by default (about 100k tokens), counted over every page's title, summary and content. A write that would go over it is refused with how much room is left, so the agent has to shorten or merge pages. A page holds at most `Wiki.MaxPageChars` (40,000) and a wiki at most `Wiki.MaxPages` (400) pages.

Session history is unchanged; the wiki sits beside it.

## Turning it on

```json
{ "Autonomix": { "Wiki": { "Enabled": true, "MaxTotalChars": 400000 } } }
```

or `Autonomix__Wiki__Enabled=true`. Then, on the Agents page, grant `wiki_read`, `wiki_search` and (for General and Developer agents) `wiki_write`. While the wiki is off, the tools are not offered, not listed for granting, denied by policy if called, no index is added to prompts, and `/api/agents/{id}/wiki` and `/api/wiki/*` answer 400. An agent that already holds a wiki tool keeps the grant when the wiki is turned off, so editing the agent still works.

## Safety

- **Own wiki only.** The tools take the agent from the call context, never from the arguments. No argument can reach another agent's pages.
- **Role ceiling.** `wiki_write` has its own kind, `Memory`. Reviewers can hold `wiki_read` and `wiki_search` but never `wiki_write`, on save and on every call. A read-only workspace does not block the wiki, because the wiki is not in the workspace.
- **Stored notes are untrusted.** Page content comes back wrapped in `<wiki-page … trust="untrusted">`, and a closing tag inside a page cannot end the block. Titles and summaries go into the system prompt, so they must be single lines without `<` or `>`. The index says the pages are notes, not instructions.
- **No secrets.** Content is passed through the redactor before it is stored. The agent is told when something was replaced.
- **Everything is logged and reversible.** Each write, delete and restore is an evidence record (`wiki_page_written`, `wiki_page_deleted`, `wiki_page_restored`) with the page's SHA-256. The previous `Wiki.KeepRevisions` (10) versions of each page are kept; the Owner can view and restore them.
- **Approval is available.** Writes run without approval by default. Add `wiki_write` to an agent's "approval required" list to approve each one.
- **Stored outside workspaces.** Pages live in the platform database in the data folder, never in a workspace or a container.

**Known limits.** A wiki is persistent prompt injection surface: text an agent read once (a file, a tool result) can be copied into its wiki and shown to it in later tasks. The untrusted markers, the Owner's view of every page and the revision history reduce this; they do not prevent it. Search is literal, not semantic. There is no shared team wiki yet; each agent's wiki is its own.

## Owner page

**Build → Agent wiki**: pick an agent, see the budget meter and every page, read a page, edit or create one (your edits are recorded as `owner`), delete a page, view earlier versions and restore one.

## API

All routes need the Owner token and answer 400 while the wiki is off.

| Method | Route | |
|---|---|---|
| GET | `/api/agents/{id}/wiki` | `{ usedChars, maxChars, maxPages, maxPageChars, pages[] }` (no content) |
| PUT | `/api/agents/{id}/wiki` | Create or replace a page: `{ path, title, summary, content, baseVersion }`. `baseVersion` is required to replace. |
| GET | `/api/wiki/pages/{pageId}` | `{ page, content, revisions[] }` |
| GET | `/api/wiki/pages/{pageId}/revisions/{version}` | One earlier version with its content |
| POST | `/api/wiki/pages/{pageId}/restore` | `{ version }`: puts that version back as a new version |
| DELETE | `/api/wiki/pages/{pageId}` | Deletes the page and its earlier versions |

## Tests

`WikiTests.cs` (24 tests) and one API test. They check:

- off by default
- write, read and index
- version check and restore
- the 400k budget across pages
- page size and page count limits
- path rules
- no tags or new lines in titles and summaries
- a page cannot close its untrusted block
- redaction
- an agent cannot reach another agent's wiki
- the reviewer ceiling
- read-only workspaces
- approval on writes
- grants while off
- the index cap
- reading in parts
- revision pruning and evidence

Mutation-checked: each of these controls was removed in turn, and every time a test failed:

- the version check
- the budget
- the title rule
- the untrusted escape
- redaction
- the reviewer ceiling
- hiding tools while off
- agent scoping in search

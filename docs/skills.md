---
title: Skills
nav_order: 7
---

# Skills subsystem

Skills are named markdown procedure documents that the agent accumulates over time and consults
to handle recurring tasks correctly and consistently. Unlike memories (which store facts and
preferences), skills store *how to do something* — step-by-step instructions, decision trees,
and tool-invocation patterns.

---

## Data model

```csharp
public sealed record Skill(
    string Name,        // Hierarchical identifier, e.g. "plan-meeting" or "mcp/email"
    string Summary,     // One-line description (≤15 words); shown in the skill index
    string Content,     // Full markdown procedure the agent reads and follows
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt = null,
    DateTimeOffset? LastUsedAt = null,
    IReadOnlyList<string>? SeeAlso = null,           // Related skill names, names only (see below)
    IReadOnlyList<SkillResource>? Manifest = null,   // Attached resources (wisps, scripts, schemas)
    SkillSurfaceBaseline? SurfaceBaseline = null,    // mcp/{server} freshness baseline
    bool CodeOwned = false,                          // Starter tool guide maintained in code
    IReadOnlyList<string>? Requires = null           // Skills loaded in full with this one (#910)
);
```

### Naming conventions

Skill names use lowercase, hyphens, and optional `/` path separators:

- `plan-meeting` — simple single-purpose skill
- `mcp/email` — domain-grouped skill (`mcp` prefix)
- `research/summarize-paper` — nested grouping

The `/` separator enables **prefix cluster detection** during dream consolidation (see below).

---

## Storage

`FileSkillStore` (`src/RockBot.Host/FileSkillStore.cs`) persists each skill as a JSON file:

```
{agentDataPath}/skills/{name}.json
```

Path separators in the name become directory separators, so `mcp/email` is stored at
`skills/mcp/email.json`. The store maintains a lazy-loaded in-memory index for fast lookups,
protected by a `SemaphoreSlim` for thread safety.

---

## Discovery and injection

### Session-level index (once per session)

At the start of each session, all skills are listed and a compact index is injected into the
system prompt:

```
Available skills (use get_skill to load full instructions):
- mcp/email: Send email via an MCP-connected mail server
- plan-meeting: Schedule meetings and invite attendees
- research/summarize-paper: Summarize an academic paper into key points
```

This gives the agent a complete catalog. Full skill content is loaded on demand via `get_skill`.

### Per-turn BM25 recall

Every user message triggers a BM25 search against the skill index (name + summary). The top 5
matching skills not yet injected this session are surfaced as:

```
Relevant skills for this message: mcp/email, mcp/guide
```

This means skills bubble up as the conversation topic shifts — the agent doesn't need to know in
advance which skill it needs.

**Document text for BM25:** skill name (with `/` and `-` replaced by spaces) + summary.
So `mcp/email` ranked against the query `"send email attachment"` scores on tokens
`"mcp email send email via mcp connected mail server"`.

### See-also injection (serendipitous discovery)

When a skill is recalled via BM25, its `SeeAlso` references are immediately checked. Any
referenced skill not yet seen this session is injected as:

```
Related skills (see-also): mcp/guide, mcp/calendar
```

This enables serendipitous discovery — the agent learns about `mcp/guide` when it recalls
`mcp/email`, even if the query wouldn't have matched `mcp/guide` directly.

### Requires links and domain skills (#910)

Rules about how to handle a kind of work (email, calendar, files) live in one **domain skill**
(e.g. `email-handling`). The guides of the tools that do that work link to it with
`Requires` — set by the agent with `set_skill_requires`, allowed on code-owned guides too, since a
link is metadata rather than content (startup re-sync keeps it). Unlike `SeeAlso`, a required skill
arrives as a full body, framed as standing rules (`RequiredSkillFraming`), on top of the one-body
recall pick.

Required bodies are loaded in four places:

| Trigger | Where |
|---|---|
| Up-front recall picks a skill (main path), or recalls any skill (worker path) | `AgentContextBuilder` |
| Completion re-prompt injects a skill | `AgentLoopRunner.EnrichContextForRepromptAsync` |
| A run's first call to a guide's tools | `RequiredSkillsContext` (native loop and text loop) |
| A scheduled task names skills in `ScheduledTask.Skills` | `TaskSkillInjection`, every fire |

Tool-triggered loading maps a call to guides with `ToolGuideResolver`: `mcp_invoke_tool` /
`mcp_get_service_details` / the other `mcp_*` server tools and typed `{server}__{tool}` calls map to
`mcp/{server}`, its `mcp/{server}/*` sub-skills and the `mcp` guide; `get_skill` and
`get_tool_guide` map to the named skill; other tools map to the code-owned guide whose
`IToolSkillProvider.ToolNames` lists them (`files`, `web`, `scheduling`, `scripts`, `a2a`).
Nested calls a batch tool reports (`spawn_wisps`) count too. The bodies arrive as system notes
placed after the call's result (`ContextNoteChatClient`), once per run unless already in context.
Each further call to the guide's tools refreshes their skill-body aging clock; once the work moves
on they age out like any recalled body, and come back if the tools are used again.

Limits (`SkillRequires`): links are followed 2 deep with a cycle guard, at most 4 skills per
trigger, and a body over 6,000 characters arrives as its summary plus a `get_skill` pointer. A
required name that matches no skill is logged and reported to the model, never skipped silently.
Loading a required skill counts as use (`LastUsedAt`), and the stale-skill prune keeps any skill
something requires.

Links are kept pointing at real skills: `delete_skill` removes the deleted name from every
requires list (and, where the run has the task store — conversations and scheduled tasks — from
scheduled tasks' skills lists) and says where; dream merges carry the sources' links onto the
merged skill and point links to a merged-away name at it; the optimize and skill-gap passes keep a
rewritten skill's links; the `mcp/` name migration rewrites links on rename. The dream's task
domain-rules check lists any link that still dangles.

---

## Skill tools

The LLM can call these tools (registered via `SkillTools`):

| Tool | Purpose |
|---|---|
| `get_skill(name)` | Load full skill content; records usage for dream optimization |
| `save_skill(name, content, resources?)` | Create or update a skill. `resources` omitted keeps the current ones, `[]` removes them all, a list replaces them |
| `remove_skill_resource(skillName, filename)` | Remove one resource from a skill. Warns when a scheduled task gates on it (that task then runs its LLM turn every fire until `set_task_gate` clears or moves the gate); reports text that still mentions it |
| `list_skills()` | List all skills with summaries |
| `delete_skill(name)` | Remove a skill; unlinks it from requires lists (and task skills where the run has the task store) |
| `set_skill_requires(name, requires)` | Set the skills loaded in full with this one (allowed on code-owned guides) |
| `promote_skill_asset(skillName, filename, type, description, content)` | Add one working asset (wisp, script, schema) to a skill as a provisional resource. Offered to the primary agent, scheduled tasks and subagents |

When `save_skill` is called, a background task immediately generates a one-sentence summary (≤15
words) for the skill index. The skill is persisted first; summary generation never blocks the
response.

---

## Usage tracking

`FileSkillUsageStore` appends a `SkillInvocationEvent` to a per-session JSONL file every time
`get_skill` is called:

```
{agentDataPath}/skill-usage/{sessionId}.jsonl
```

Each event records: `skillName`, `sessionId`, `timestamp`.

The file name is the session id with `/` turned into `~`, so the directory stays flat: a
scheduled task's session `patrol/{task}` writes `patrol~{task}.jsonl`. `~`, `%`, `\` and any
character a file name can't hold become `%XX`, so two session ids never share a file. The tool-call log names its files the same way. Before #848 these
two logs tried to write `patrol/{task}.jsonl` into a subdirectory that did not exist, so no
scheduled task's skill use or tool calls were ever recorded.

The dream cycle queries the last 30 days of events to:
- Annotate skills with usage counts in the consolidation prompt
- Build co-occurrence maps (skills used together in the same session)
- Identify sessions associated with poor quality signals

---

## Starter skills

`StarterSkillService` syncs the skill store at agent startup from registered
`IToolSkillProvider` implementations. Each provider's usage guide is stored as a skill under
the provider's name, for example:

| Provider | Skill name | Contents |
|---|---|---|
| `SkillToolSkillProvider` | `skills` | When and how to create, retrieve, and update skills and rules |
| `MemoryToolSkillProvider` | `memory` | How to use long-term, working, and conversation memory |
| `McpToolSkillProvider` | `mcp` | How to discover, invoke, and register MCP tools |

Other guides include `files`, `subagent`, `worker`, `wisp`, `a2a`, `service-search`,
`scripts`, `scheduling`, `web` and `memory-audit`, depending on which tool services are
registered.

**Code owns these skills** (#699). They are stored with `codeOwned: true`, and on every
startup a missing copy is seeded and a copy whose content or summary differs from code — an
edited copy included — is overwritten. A re-sync keeps the skill's `createdAt`, `lastUsedAt`,
`seeAlso` and attached resources. A flagged skill whose guide is no longer registered is
released back to an ordinary skill.

Nothing else changes them:

- `save_skill`, `edit_skill` and `delete_skill` refuse a code-owned skill and suggest a
  companion skill such as `{guide}-learned` instead. `get_skill` and `promote_skill_asset`
  work as usual.
- The dream passes never show them to the LLM, and drop any merge, rewrite, deletion or new
  skill that names one. Wisp-failure lessons about a guide go to its `{guide}-learned`
  companion, which lists the guide in `seeAlso`.
- A repair ticket (`SkillBody`) aimed at one is applied to its `{guide}-learned` companion
  instead. A `replaceSection` for a section the companion lacks adds it there; a
  `deleteSection` of the guide's own text fails. Reverting deletes a companion the ticket
  created.
- The MCP skill-name migration skips them.

**Lessons travel with the guide.** Wherever a guide is delivered — `get_tool_guide`,
`get_skill`, or per-turn auto-recall (main and worker contexts) — the text of its
`{guide}-learned` companion is appended under `## Lessons learned (skill: {guide}-learned)`,
minus the companion's stub preamble. A companion over 4,000 characters is reduced to its
summary and a `get_skill` pointer. In auto-recall the companion is marked recalled for the
session so it isn't injected a second time, and it's skipped if it was already injected
earlier. An explicit load (`get_tool_guide`, `get_skill`) also stamps the companion's
`lastUsedAt`, so the dream prune keeps lessons that are being read.

---

## Dream cycle — skill passes

The dream service (`DreamService`) runs four skill-related passes on each cycle:

### Pass 1 — Skill gap detection

Scans the conversation log for recurring request patterns the agent hasn't formalized into a
skill yet. Runs *before* consolidation so any new skills are included in the deduplication pass.

**Pattern-frequency signal:** The first user message from each session is tokenized and
cross-session term frequencies are computed. Terms appearing in 2+ sessions are injected into
the prompt as strong signals:

```
Recurring topics across sessions (term frequency ≥ 2 sessions):
- "email": 4 session(s)
- "summarize": 3 session(s)
```

The directive instructs the LLM to create a skill only when the same type of request appears 2+
times across sessions. High-frequency terms lower the threshold for proactive creation.

### Pass 2 — Skill consolidation

Reviews all skills for semantic overlap, near-duplication, and opportunities for abstraction.

**Inputs provided to the LLM:**
- All skills with content, usage counts (last 30 days), and co-occurrence annotations
- `[sparse-content: may need examples or steps]` annotation on skills with < 200 chars of content
  that were created more than 7 days ago
- Top 10 co-used skill pairs across sessions
- **Prefix cluster section** — skills grouped by name prefix:
  ```
  Skill name-prefix clusters:
  - 'mcp/*': mcp/calendar, mcp/email, mcp/weather
  ```

**What the LLM can do:**
1. Merge overlapping skills into improved combined ones
2. Create an abstract parent guide skill for prefix clusters — e.g. `mcp/guide` as a
   "when to use which" dispatch reference (conceptual, not procedural)
3. Populate `seeAlso` on any skill with related skill names (siblings, co-used, complements)
4. Delete redundant skills (exhaustive deletion contract: source names must appear in `toDelete`)

**Safety guard:** The service refuses to execute deletions if no replacement skills are being
saved — this prevents an LLM directive violation from silently destroying the skill library.

### Pass 3 — Skill optimization

Improves skills based on quality signals:

**At-risk skills** (existing behavior): Skills used in sessions that have Correction feedback or
poor/fair SessionSummary signals are rewritten with the failure context appended.

**Sparse skills** (new): Skills with < 200 chars of content and created more than 7 days ago are
included even without failure signals. Their section of the prompt is labeled:

```
## Skill: mcp/email [SPARSE]
...
### Review note: This skill has minimal content. Expand it with concrete steps, examples, and edge cases.
```

This ensures skills that are frequently recalled but never improved get expanded before they
cause problems.

### Pass 4 — Conceptual parent skill creation

Handled within the consolidation pass: when the prefix cluster section shows a cluster with 2+
members and no adequate guide exists, the LLM is instructed to create a `{prefix}/guide` skill
as a decision-tree / when-to-use reference.

Parent skills are **conceptual** (help the agent choose between siblings); leaf skills remain
**procedural** (step-by-step instructions for actually doing the thing).

---

## Configuration

```csharp
public sealed class SkillOptions
{
    public string BasePath { get; set; } = "skills";          // Relative to agent data path
    public string UsageBasePath { get; set; } = "skill-usage"; // Relative to agent data path
}
```

```csharp
public sealed class DreamOptions
{
    public string SkillDirectivePath { get; set; } = "skill-dream.md";       // Consolidation prompt
    public string SkillOptimizeDirectivePath { get; set; } = "skill-optimize.md"; // Optimization prompt
    public string SkillGapDirectivePath { get; set; } = "skill-gap.md";       // Gap detection prompt
    public bool SkillGapEnabled { get; set; } = true;
}
```

Custom directive files override the built-in fallbacks. Place them on the agent data volume at
the configured paths.

---

## DI registration

```csharp
builder
    .WithSkills()                    // FileSkillStore + FileSkillUsageStore + StarterSkillService
    .WithConversationLog()           // Required for skill gap detection
    .WithFeedback()                  // Required for skill optimization
    .WithDreaming()                  // Enables all dream passes
```

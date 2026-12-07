---
title: Dream service
nav_order: 11
---

# Dream service

The dream service is a background `IHostedService` that runs on a configurable timer to
autonomously refine the agent's accumulated knowledge — consolidating memory, improving skills,
inferring preferences, and detecting gaps — without any user interaction.

The key design principle: the dream cycle **refactors the knowledge graph**, it does not update
the agent's goals or system prompt. Every change it makes is to the persistent stores (memory,
skills) that get surfaced at runtime via BM25 recall.

---

## Scheduling

The service backs off if the LLM client is busy. While the LLM is processing a user request,
the dream cycle polls every 5 seconds and waits rather than queuing behind an active turn.

```
Startup
  └── InitialDelay (default 5 min)
        └── DreamCycle
              └── Interval (default 4 hrs)
                    └── DreamCycle
                          └── ...
```

---

## Passes

Each dream cycle runs a log-retention pass followed by five knowledge passes in sequence.
Passes that depend on optional services (`IConversationLog`, `IFeedbackStore`,
`ISkillUsageStore`) are skipped when those services are not registered.

### The change gate

Most passes are *delta-driven*: they read the conversation log, a time-windowed slice of a
telemetry log, or a work queue, and return early when there is nothing new. An idle agent costs
nothing for those — the conversation log is cleared at the end of every cycle, so after a quiet
day it is empty and six passes no-op on the first line.

A handful are *corpus-wide* instead. Skill consolidation ships the whole skill catalog, graph
consolidation the whole graph, the contradiction sweep the whole claim/feedback corpus, identity
reflection its full experiential context. Ungated, these re-ask the model the same question about
the same bytes on every cycle forever, and the prompt scales with corpus size rather than with
how much the agent actually did. `DreamPassLedger` gates them: each hashes the corpus it is about
to describe and skips the LLM call when the hash matches what it last ran on.

Three details make it safe rather than merely cheap:

- **The fingerprint covers the corpus, not statistics derived from it.** Skill usage counts and
  co-occurrence tallies are 30-day rolling annotations that drift on their own as old events age
  out; importance scores are rewritten by the decay pass every cycle. Hashing those would mean
  nothing was ever "unchanged" and the gate would never fire.
- **`DreamPassMaxSkipInterval` (default 7 days) forces a run regardless.** Some directives are
  time-dependent in ways a content hash cannot see — graph consolidation prunes entities by
  staleness, so an untouched graph still becomes prunable through the passage of time. The floor
  bounds cost without switching such behaviour off.
- **The stamp is recorded only after the model returns usable JSON.** A failed or unparseable
  call is retried next cycle rather than being mistaken for a completed one.

The ledger lives at `{BasePath}/dream-pass-ledger.json` so the gate survives a restart. A missing
or corrupt ledger degrades to "run everything once", never to "skip something forever". Set
`DreamPassChangeGateEnabled: false` to restore the previous run-every-cycle behaviour.

Two related bounds close the same kind of leak elsewhere:

- **Tier routing review** reads its append-only log through a `TierRoutingReviewWindow` (default
  14 days). Without a window the pass always saw the same trailing 200 entries and could never
  run out of input.
- **Memory consolidation's duplicate-cluster carve-out** skips clusters in which every member
  is already reviewed-and-unchanged. Such a cluster was, by construction, shown to the model
  together on the cycle that stamped it; re-offering it every cycle re-asks an answered question
  and quietly undid the reviewed-and-unchanged gate for exactly the entries most likely to sit in
  a cluster. One new or edited member re-opens the whole cluster.
- **A settled cluster is not settled forever.** Skipping it permanently made one "leave them
  separate" answer final, and reworded duplicates of the same fact stayed live for weeks. Every
  member of a cluster the pass shows and leaves entirely intact is stamped
  `consolidationDeclinedCluster` / `consolidationDeclinedAt` / `consolidationDeclinedCount`
  (metadata only, so the review fingerprint still matches). The cluster is offered again once
  `Dream:SettledClusterReopenInterval` (default 7 days) × 2^(declines − 1) has passed since the
  last decline, capped at `Dream:SettledClusterReopenMaxInterval` (default 56 days). A cluster
  with no matching stamp (settled before stamps existed, or since reshaped) waits one interval
  from its latest review. At most `Dream:SettledClusterReopenMaxPerCycle` (default 10) clusters
  reopen per pass, longest-overdue first. Reopened members are **merge-only**: a standalone prune
  of one is ignored, so re-asking the duplicate question does not re-expose them to deletion.
  The memory audit reports `declinedDuplicateClustersLive` and the highest decline count.
  Set the interval to `0` to restore never-reopen.

### Pass 0 — Log retention

Runs **first and unconditionally**, before the knowledge passes — and crucially before the
"fewer than two memories → early return" guard, so the append-only logs are capped on every
cycle even when there is nothing to consolidate.

The agent's append-only JSONL telemetry logs (skill-usage, tool-call, feedback,
skill-resource-usage, wisp-executions) have no rotation of their own, so without this pass
they grow forever. The pass resolves every registered `IPrunableLog` and applies the
configured `LogRetentionPolicy`. Each log knows its own on-disk shape and delegates the file
work to the shared `JsonlLogRetention` helper:

| Log | Shape | Retention applied |
|---|---|---|
| skill-usage, tool-call, feedback | per-session directory of `{sessionId}.jsonl` | delete files older than `LogRetentionMaxFileAge` (by last-write time); cap the directory at `LogRetentionMaxFilesPerDirectory` (oldest dropped first); then line-trim each surviving file to `LogRetentionMaxLinesPerFile` under that session's write lock |
| skill-resource-usage, wisp-executions | single append-only file | trim to the last `LogRetentionMaxLinesPerFile` lines (atomic temp-file rewrite, serialized against the writer) |
| `action-gate/audit.jsonl` (#880) | single append-only file | drop lines whose `at` is older than `LogRetentionMaxFileAge` (undatable lines are kept), then trim to the last `LogRetentionMaxLinesPerFile` lines; both under the writer's lock |

Retention is best-effort: a failure pruning one log is logged and does not abort the sweep or
the rest of the dream cycle. A non-positive value disables the corresponding dimension.

The per-session line-trim is what bounds a *persistent* session file — `blazor-session.jsonl`,
`cli-session.jsonl` — that age/count pruning alone never reaps, because such a file is written
continuously (never aged out by last-write time) and is never the oldest file (never
count-pruned). On a long-running deployment the UI session's tool-call log is the largest single
file; line-trimming holds it to `LogRetentionMaxLinesPerFile`. Trimming reuses the store's own
per-session semaphore, so it can never race a concurrent append. (Scope matches age/count
pruning — top-level `{sessionId}.jsonl` files only; namespaced session files in subdirectories
are not swept.)

**Enabled/disabled by:** `DreamOptions.LogRetentionEnabled` (default `true`).

### Pass 0b — Archive purge

Hard-deletes memory entries archived longer ago than `DreamOptions.MemoryArchiveRetention`
(default 90 days). Runs before consolidation so the retention window is measured from the
archive event rather than from whatever the current cycle is about to archive.

Requires the store to implement `IArchivedMemoryMaintenance`; with a store that does not,
`ArchiveAsync` falls back to a hard delete and there is nothing to purge. A non-positive
retention keeps archived entries forever.

**The high-value floor applies here too.** This is the only remaining path that destroys
long-term memory, so an entry above `Dream:PruningProtectionImportance` or
`Dream:PruningProtectionReinforcementCount` is kept past the retention window rather than
purged, and the pass logs `{Purged} purged, {Kept} kept above the high-value floor`. Note that
importance is frozen at archive time and never decays afterwards, so in practice it is the
reinforcement half of the floor that bites — an entry observed dozens of times and then
archived by a merge nobody reviewed is exactly what should outlive retention.

### Pass 1 — Memory consolidation

**Input:** a *gated subset* of long-term memory entries + recent feedback signals (last 7
days, up to 50). Each entry is rendered with its temporal context — `first=` (CreatedAt),
`last=` (LastSeenAt), `reinforced=N×` (ReinforcementCount), and `subject=...` when
subject-time metadata is present — so the LLM can reason about whether similar-sounding
entries describe the same durable fact or distinct moments.

**Minimum interval between passes.** A dream cycle fires `Dream:InitialDelay` after every
process start as well as on the cron schedule, so consolidation cadence used to track the
deploy schedule rather than the corpus — ten deploys over three days produced roughly fifteen
cycles and 121 archives in one of those days, all of them re-asking the same questions about
the same entries. A pass reached sooner than `Dream:ConsolidationMinInterval` (default 6 hours)
after the last *completed* one logs `memory consolidation skipped — last completed …` and
returns without calling the LLM. Completion is recorded in the dream pass ledger on the agent
profile volume, so the interval survives the restarts it exists to absorb. Set it to zero to
disable the floor.

**Exact duplicates are folded first, without the LLM.** Before decay, gating or any model call,
the pass groups live entries that share a category and whose content is identical once
whitespace is collapsed. The oldest copy survives with its text unchanged. The other copies'
tags, reinforcement count (summed), importance and last-seen (maximum) and any metadata the
survivor lacks are folded into it, and the copies are archived `merged into <survivor>`. The
survivor lists them under `foldedFrom`, not `mergedFrom`, because the audit reads `mergedFrom`
as model-written prose and a fold writes none. Copies in different categories, and feedback or
capability-claim entries, are left for consolidation.

This closes a gap the reviewed-and-unchanged gate opened. Once the model had seen a cluster of
byte-identical copies and declined to merge them, every member carried a matching stamp, the
cluster read as settled, and the copies stayed live for good. (Settled clusters now reopen on a
cooldown, but identical text needs no model judgement at all.) The fold is controlled by
`Dream:MemoryExactDuplicateFoldEnabled` (default `true`) independently of
`Dream:MemoryConsolidationEnabled`, since that toggle guards against LLM rewrites and a fold
rewrites nothing. The audit's pause marker still stops it.

**Duplicates are avoided at save time, not just merged here.** `IMemoryDeduplicator` compares
an incoming entry against the live corpus before writing it, and reinforces or extends the
matching entry instead of creating a near-copy — see [memory.md](memory.md). Consolidation is
still the backstop for duplicates that are worded too differently to match, but it is no longer
the only thing standing between the corpus and unbounded growth. The save-time cosine threshold
(`Memory:DedupeSimilarityThreshold`) is deliberately the same 0.88 as
`Dream:ConsolidationSimilarityThreshold`: anything caught at save time would have been clustered
as a near-duplicate here anyway. Keep them aligned when tuning either.

**Candidate gating — what the LLM is allowed to see.** An entry becomes eligible only if it
is (a) new or changed since its last review, or (b) part of a near-duplicate cluster. Anything
else is withheld and therefore cannot be archived this cycle. Enforcement is in code, not just
in the prompt: the source lookup used for merge arithmetic is keyed on the eligible set, so an
ID the model invents or remembers from a previous cycle resolves to nothing.

This exists because exposure compounds. Handing over the whole corpus every cycle means every
entry is re-tried for deletion every cycle; at the default twice-daily cadence, a
one-in-a-thousand misjudgement per entry per cycle loses roughly half the corpus in a year.
Gating makes it roughly one decision per entry per content change.

- Review state is a content fingerprint (`consolidationReviewedHash` in entry metadata), so
  any write path — reinforcement, a tool edit, a prior merge — re-opens an entry for review,
  while importance decay (which changes score and `UpdatedAt`, not content) does not.
- Clustering comes from `IMemoryDuplicateCandidates` on the store: cosine over embeddings
  where available, Jaccard over content tokens otherwise, so BM25-only deployments still
  deduplicate. Controlled by `Dream:ConsolidationSimilarityThreshold` (default 0.88) and
  `Dream:ConsolidationMaxClusterSize` (default 3). The cluster cap bounds *eligibility*, not
  merge size — the model may propose a merge over any subset of what it is shown, and in
  practice does produce merges with more sources than this value. Large merges are constrained
  by the coverage check below rather than by a count.
- If the near-duplicate scan fails, the pass degrades to unreviewed-only rather than falling
  back to the whole corpus.

**What the LLM does:**
- Merges duplicate and near-duplicate entries into single improved entries, including
  widely-separated observations of the same durable fact (treating them as reinforcement,
  not novelty)
- Preserves topically-similar entries that describe distinct real-world moments (different
  trips, meetings, incidents) — especially when subject-time differs sharply
- Refines categories (e.g. promotes `general` entries to more specific categories)
- Flags noisy, low-value, or fully superseded entries for removal
- Mines `Correction` feedback for anti-patterns and writes them to `anti-patterns/{domain}`

**Temporal-field arithmetic on merge (computed by the host, not the LLM):**

- `CreatedAt` = `min(sources.CreatedAt)` (first-seen preserved)
- `LastSeenAt` = `max(sources.LastSeenAt)` (reinforcement, never reset to `now`)
- `ReinforcementCount` = `sum(sources.ReinforcementCount)`
- `Metadata` = subject-time keys merged via `MergeSubjectTimeMetadata` (start/end widen,
  point prefers most-specific); other metadata keys are dropped

This division keeps the LLM focused on *what to merge* and prevents dream housekeeping from
stamping every reprocessed entry as "just observed." See `dream.md` for the Temporal merging
rules the LLM is given.

**Removals are archived, never deleted.** Consolidation calls `ILongTermMemory.ArchiveAsync`,
which hides an entry from search while keeping it on disk and retrievable by ID. The archive
purge pass hard-deletes entries archived longer ago than `Dream:MemoryArchiveRetention`
(default 90 days), so a wrong merge or a wrong "ephemeral" call costs recall for a while
rather than costing the fact. Every archive is logged at Information with the entry's content
inline, which is what makes a bad cycle reviewable without restoring a volume backup.
`IArchivedMemoryMaintenance.RestoreAsync` puts an entry back.

**Merge coverage check.** Before a merge is applied, the specifics in its sources — proper
nouns, acronyms, and multi-digit numbers — must all appear in the merged text. If any is
missing the merge is rejected outright: nothing is saved and the sources are left alone. This
is what catches the characteristic failure, a plausible-reading merge that keeps the
machine-readable half of an entry and quietly drops a name or a date.

**A rejected merge gets one repair attempt.** Rejection alone left the duplicate cluster in
place, so the next cycle proposed the same merge and the check rejected it the same way — a live
corpus rejected one six-source merge five times in eight cycles, and every one of those cycles
spent a merge slot on it. When `Dream:MergeRepairEnabled` is set (default true), the pass makes a
second, much narrower LLM call: here is the merged text, here are the sources, here are the exact
strings you dropped, put them back. The revision faces the same coverage check, so a bad repair
lands exactly where the rejection would have and the sources are still kept. Attempts are capped
at `Dream:MergeRepairMaxPerCycle` (default 10) so a cycle that merges badly across the board
cannot become an unbounded run of calls. Repairs are logged at Information
(`repaired merge of [...] — restored N specific(s)`) and counted in the safeguards line.

**Vocabulary is per-deployment.** Which capitalized words count as ordinary language rather
than as detail is not portable between agents, so it lives in
`merge-coverage-vocabulary.json` on the agent profile volume (next to `tier-selector.json`),
re-read at the top of every cycle:

```json
{
  "extraCommonWords":        ["briefing", "triage"],
  "alwaysSpecificWords":     ["May", "Will", "Rose"],
  "numericExemptCategories": ["metrics/cost"]
}
```

`extraCommonWords` suppresses domain noise. `alwaysSpecificWords` reclaims words from the
built-in generic-English baseline and takes precedence over it — this matters most for agents
whose people or characters collide with ordinary English. The baseline contains `may`, `will`,
`some`, `first` and `last`, so a storytelling agent with a character named **May** or **Will**
should list them here. A malformed file falls back to the baseline with a warning; coverage
checking is never disabled by bad config.

**The two lists are scoped differently, on purpose.** A capitalized word is only evidence of a
proper noun when it is *not* sentence-initial, so:

| | Sentence-initial | Mid-sentence |
|---|---|---|
| Built-in baseline | applies | **does not apply** |
| `extraCommonWords` | applies | applies |
| `alwaysSpecificWords` | wins over both | wins over both |

The baseline is generic English that no operator chose, so applying it mid-phrase is what would
strip a character named May of protection, and what made `Personal`, `Class`, `Benefit` and
`Extended` too dangerous to add despite reading as noise — they name real things in *OneDrive
Personal*, *Blazor Online Class* and *MVP Azure Extended Benefit*. Position-scoping the baseline
protects those automatically and makes it safe to extend, which is why openers like `valid`,
`direct`, `alternative` and `through` are now in it.

`extraCommonWords` is the opposite: an explicit, corpus-specific judgement, so it applies in
every position. That is what lets a deployment suppress framing noise such as `Rocky`, which
appears mid-sentence (*"in Rocky's environment, calendar-mcp requires…"*) far more often than
not. The tradeoff is real — a word added here loses protection everywhere — so the guidance to
be conservative still stands. A name that must never be dropped goes in `alwaysSpecificWords`.

**Equivalent date spellings.** A month name is credited when the merged text carries the same
date numerically — source *"August 19, 2026"*, merge *"2026-08-19"* — and vice versa. This was
the single largest source of false rejections on a live corpus: `August` alone accounted for 13
of 70 rejections across eight cycles, every one a merge that normalized the date and kept the
day and year intact. Two guards keep it narrow: the month must appear adjacent to a day or year
*in the source* (so a person or release named August is never credited), and when the source's
date carries a year the numeric date must carry the same one. A merge that drops the date in
both spellings is still rejected.

**Corpus evidence beats position.** A word the merge's own sources also write in all-lowercase
form is ordinary language wherever else it is capitalized. *"Marking a task complete"* reads as a
proper noun mid-phrase, but a sibling source says *"marking"*; *"Contact IDs are account-scoped"*
is followed by *"the contact ids"*. Both rejected the same clusters cycle after cycle. The
evidence is the text itself rather than a curated list, so it cannot unprotect a name that never
appears lowercase — Eventbrite, Xebia and Austin stay required — and `alwaysSpecificWords` still
overrides it, which is the escape hatch for a character whose name is also an ordinary word in
the same prose.

**Numbers can be exempted by category.** Some entries restate figures the agent recomputes from
telemetry every cycle — routing averages, cost ratios, call counts. By the time a merge is
proposed the number has already moved, so demanding it verbatim rejects the same cluster forever
to preserve a value nobody wants preserved. `numericExemptCategories` names the categories where
numbers are not required to survive; `anti-patterns/routing` is built in and cannot be removed.
Matching is segment-aware (`anti-patterns/routing` covers `anti-patterns/routing/high-tier` but
not `anti-patterns/routing-notes`). The exemption skips the whole numeric check for those
entries, **dates included** — a month-name date is still caught by the capitalized-word pass, a
bare `2026-08-19` is not — so only list categories whose numbers are genuinely disposable.

Note the shape of these fixes: they widen what counts as *covering* a specific rather than
removing the requirement. Adding a word to a common list unprotects it everywhere, permanently;
an equivalence can only be satisfied by an equivalent form actually being present. Prefer the
latter — a false rejection is not one wasted merge but a duplicate cluster that re-proposes and
re-fails every cycle, one of which was observed rejected five times in eight cycles.

The check is deliberately biased toward rejection, because the costs are asymmetric: a false
rejection leaves a duplicate pair alive for another cycle, while a false acceptance destroys
the only record of how a fact was worded. Measured against a real 148-entry corpus, it rejects
0% of merges that preserve all source content and catches 83% of merges that drop a source
outright (the remainder being pairs where one source's specifics are a strict subset of the
other's — genuinely redundant). Known conservative false positives include 12h→24h clock
reformatting.

**High-value pruning floor.** Entries at or above `Dream:PruningProtectionImportance`
(default 0.80) or `Dream:PruningProtectionReinforcementCount` (default 5) can be merged, but
are never archived as standalone ephemeral. Merging preserves content and is covered by the
check above; ephemeral pruning discards a fact with nothing in its place, which is not
something to do on one model's say-so to an entry the agent has re-observed dozens of times.
This is a deterministic floor precisely because the prompt-level version did not hold —
`dream.md` already said reinforcement signals importance, and a live corpus still lost entries
reinforced 214, 106 and 80 times.

**Per-cycle summary line.** A completed pass logs one Information line carrying the numbers that
say whether the corpus is converging or churning:

```
DreamService: consolidation summary — live 828, reviewed 61, created since last run 14,
merged 3, repaired 1, rejected 2, ephemeral 5, protected 4
```

Before this, "828 live entries, 885 archived by merge over 24 days" had to be reconstructed off
the volume after the fact. `created since last run` counts entries whose `CreatedAt` postdates
the previous completed pass, which is the figure that shows whether save-time deduplication is
working.

**Provenance.** Merged entries carry `mergedFrom` (source IDs) and `mergedAt` in metadata.
Source text is not duplicated: the sources are archived rather than deleted, so those IDs
resolve via `GetAsync` for the retention window. Metadata is not part of the search surface,
so this does not affect ranking. After the purge the IDs dangle by design.

**Ordering — replacement first, then retirement.** Merged entries are saved *before* their
sources are archived, and only sources belonging to a merge that actually persisted are
retired. A `toSave` entry with blank content is skipped with a warning and its sources are
kept. (The previous order deleted everything up front and saved afterwards, so a skipped or
failed save destroyed the sources outright.)

**Exhaustive-removal contract:** The union of explicit `toDelete` IDs and all `sourceIds`
referenced in *persisted* merged entries is archived. This prevents orphaned source entries
when the LLM omits IDs from `toDelete` but lists them in `sourceIds`. IDs outside the eligible
set are ignored.

**Episode reinforcement:** When a new session revisits an existing episodic memory (found by
the episode extraction pass), the existing entry is updated with `LastSeenAt = now` and
`ReinforcementCount += 1` — episodes that span multiple sessions accumulate reinforcement
just like durable facts.

**Directive file:** `dream.md` (relative to agent data path). Built-in fallback is used when
the file does not exist.

**Importance decay (runs before consolidation):** Entries whose `LastSeenAt` is older than
the configured grace period (default 30 days) have their importance multiplied by
`0.5^(elapsedDays / HalfLifeDays)` where `elapsedDays` is the calendar time since the
entry was last touched — exponential decay with a tunable half-life. With the defaults
(grace=30, half-life=45, floor=0.10), a core 0.95 memory reaches the 0.10 floor in
roughly 6 months; a 0.30 minor fact in ~3.5 months. The curve drops quickly at high
scores and asymptotes toward the floor, matching the "rapid drop after grace, then long
slow degradation" shape appropriate for a long-running agent.

**Calendar-time invariant.** Because multiplicative decay composes — `0.5^(a/T) · 0.5^(b/T)
== 0.5^((a+b)/T)` — running the dream cycle twice a day, once a day, or once a week all
produce the same calendar-time decay curve for a given half-life. No tuning is required
when changing `CronSchedule`.

Decay is keyed on `LastSeenAt` (real reinforcement) rather than `UpdatedAt`, so a recent
dream rewrite does delay the current pass's decay (since the `elapsedDays` clock is reset
by any record write) but does not permanently shield the entry — cumulative decay over
calendar time continues to accrue as long as `LastSeenAt` stays stale. The grace period
is bounded separately: first-past-grace decay applies only post-grace elapsed time, never
retroactively into the grace window.

All three parameters are tunable via `DreamOptions.ImportanceDecayGraceDays`,
`ImportanceDecayHalfLifeDays`, and `ImportanceDecayFloor`. Set `ImportanceDecayHalfLifeDays`
to zero or negative to disable decay entirely.

---

### Pass 2 — Skill gap detection

Runs **before** consolidation so any newly-created skills are included in the deduplication
pass that follows.

**Input:** full conversation log entries grouped by session + existing skill catalog

**What the LLM does:**
- Scans for recurring request patterns not covered by an existing skill
- Creates new skills only when the same type of request appears in 2+ sessions

**Pattern-frequency signal:** The first user message per session is tokenized and cross-session
term frequencies are computed. Terms appearing in 2+ sessions are injected as an explicit
signal:

```
Recurring topics across sessions (term frequency ≥ 2 sessions):
- "email": 4 session(s)
- "summarize": 3 session(s)
```

This gives the LLM a quantitative nudge — high-frequency terms indicate recurring needs the
agent should formalize.

**Directive file:** `skill-gap.md`. Built-in fallback if not present.

**Enabled/disabled by:** `DreamOptions.SkillGapEnabled` (default `true`). Requires
`IConversationLog`.

---

### Pass 3 — Skill consolidation

**Input:** all skills with content, plus:
- Usage counts per skill (last 30 days from `ISkillUsageStore`)
- `[sparse-content]` annotation on skills with < 200 chars of content older than 7 days
- Top 10 co-used skill pairs (skills invoked in the same session)
- Prefix cluster section — skills grouped by name prefix (`mcp/*`, `research/*`, etc.)

**What the LLM does:**
1. Merges semantically overlapping skills into improved combined ones
2. Detects prefix clusters and optionally creates abstract parent guide skills
   (e.g. `mcp/guide` — a "when to use which" dispatch reference for all `mcp/*` siblings)
3. Populates `seeAlso` on each skill with related skill names (siblings, co-used, complements)
4. Prunes skills that are clearly redundant

**Safety guard:** Deletions are refused if no replacement skills are being saved. An LLM that
proposes `toDelete` entries with an empty `toSave` is treated as a directive violation and the
entire consolidation is skipped.

**Metadata preservation:** Merged skills carry forward the earliest `CreatedAt` and most recent
`LastUsedAt` from their source skills.

**Directive file:** `skill-dream.md`. Built-in fallback if not present.

---

### Pass 4 — Skill optimization

Improves skills based on quality signals. Two types of skills are reviewed:

**At-risk skills** (failure-driven): Skills used in sessions that have:
- `Correction` feedback signals (explicit user corrections)
- `SessionSummary` feedback rated `poor` or `fair`

These are sent to the LLM with their associated failure context appended. The LLM is asked to
identify what step or gap likely caused the failure and produce an improved version.

**Sparse skills** (proactive): Skills with < 200 chars of content created more than 7 days ago,
even with no failure signals. These are sent with a structural review note:

```
### Review note: This skill has minimal content.
Expand it with concrete steps, examples, and edge cases.
```

This ensures skills that are frequently recalled but never improved get expanded before they
cause problems.

Skipped entirely if no at-risk or sparse skills are found.

**Directive file:** `skill-optimize.md`. Built-in fallback if not present. Requires
`ISkillUsageStore` and `IFeedbackStore`.

---

### Pass 5 — Preference inference

**Input:** full conversation log grouped by session + recent feedback signals (last 7 days)

**What the LLM does:**
- Identifies durable user preference patterns: formatting, tool corrections, communication
  style, topic clusters
- Applies sentiment-based thresholds before writing a preference:
  - Very irritated (repeated strong correction): 1 occurrence
  - Mildly frustrated (gentle pushback): 2 occurrences
  - Minor/casual suggestion: 3+ occurrences
- Writes preferences as long-term memory entries with `category: user-preferences/inferred`
  and `tags: ["inferred"]`
- Adds `metadata["requires_user_permission"] = "true"` for preferences touching security,
  credentials, or financial decisions

The conversation log is **always cleared** after this pass regardless of LLM success or
failure, to prevent unbounded growth.

**Directive file:** `pref-dream.md`. Built-in fallback if not present. Requires
`IConversationLog`. Enabled/disabled by `DreamOptions.PreferenceInferenceEnabled`.

### Wisp failure analysis

**Input:** last 14 days of wisp execution records from `IWispExecutionLog`, grouped by
description to surface recurring patterns.

**What the LLM does:**
- Identifies recurring failure patterns (frequency ≥ 3) with classification and affected steps
- Proposes skill annotations — appends negative examples or corrected patterns to existing
  skills that generated broken wisp definitions
- Flags consistent success patterns (frequency ≥ 5, >80% success rate) as promotion candidates
  for stored wisp skills

**Directive file:** `wisp-failure-dream.md`. Built-in fallback if not present. Requires
`IWispExecutionLog` and `ISkillStore`. Enabled/disabled by
`DreamOptions.WispFailureAnalysisEnabled`.

See [Wisps — Dream-time learning](wisps.md#dream-time-learning-phase-5) for details.

### Wisp tool drift

Issue #647. This pass runs right before provisional validation. It makes no LLM call.

**Input:** every validated (non-provisional) `Wisp` resource whose manifest entry has `ToolFingerprints`. Those are the per-tool fingerprints recorded when the wisp was attached.

**What it does:** compares each recorded fingerprint with the live one from `IMcpToolDirectory`.
- If a tool's fingerprint moved, or the tool is gone from a server the agent has indexed, the pass sends the wisp back to provisional.
  - It tags the description `[tool changed: server/tool]`.
  - It resets `CreatedAt`, which restarts the provisional validation window, so only successes on the new surface can re-promote the wisp.
- When provisional validation promotes a wisp, it re-records the fingerprints and removes the tag.
- Unknown tools (server not indexed, fingerprint unavailable) are skipped.

Requires `ISkillStore` and the MCP gateway (`IMcpToolDirectory`). Enabled/disabled by `DreamOptions.WispToolDriftEnabled`.

### MCP skill refresh

Issue #615. This pass runs right after wisp failure analysis.

**Input:** every `mcp/{server}` skill that `IMcpSkillSurface.Evaluate` reports as **stale**: the server's tool surface or version changed since the skill's content was written. See [Skill freshness](../design/mcp-bridge.md#skill-freshness).

**What it does:** works through stale skills, oldest `UpdatedAt` first, up to `McpSkillRefreshMaxPerCycle` (default 5) per cycle. For each one, the LLM gets the skill's markdown and the server's current tools (descriptions and canonical input schemas). It returns `{changed, content, notes}`. The skill is saved with the rewritten content, or with its old content if `changed` is false, and either way with a new surface baseline, so it reads as fresh. The pass skips a skill, leaving it stale, when:
- the surface or the schemas can't be read; or
- another writer touched the skill while the refresh was running.

Skills whose server now runs under another name are logged as orphaned, not renamed.

The staleness check is the change gate, because a refreshed skill is no longer stale. The pass makes one LLM call per refreshed skill.

**Directive file:** `mcp-skill-refresh-dream.md`. Built-in fallback if not present. Requires `ISkillStore` and the MCP gateway (`IMcpSkillSurface`). Enabled/disabled by `DreamOptions.McpSkillRefreshEnabled`.

Skill consolidation and optimization don't look at schemas, so they carry an `mcp/` skill's baseline forward instead of refreshing it.

### Scheduled-task efficiency

Issue #848. This pass runs right after the scheduled-task tier pass. Every other self-improvement pass is triggered by a failure or a frequency, so a recurring task that succeeds every week at a high cost trips none of them. An example is re-reading a whole mailbox to report "nothing new".

**Selection** (`ScheduledTaskEfficiencyAdvisor`, deterministic) picks a task when all of these hold:
- it is a recurring user task (not a system task, not run-once);
- it has at least `EfficiencyMinRuns` (3) runs since it was created or last optimized, so each change is judged on runs made after it;
- its median cost is at least `EfficiencyMinMedianCostUsd` ($0.10) a run;
- it shows at least one signal:
  - at least 3 runs sent the same report or none. Reports are compared by a hash with case, whitespace and digits folded. Gated skips don't count.
  - a run repeated a read-only fetch it had already made (`RunFetchRegistry.Repeats`);
  - a median of at least `EfficiencyMinToolCalls` (15) tool calls per run.

At most `EfficiencyMaxTasksPerCycle` (3) tasks are reviewed per cycle, costliest first. The per-run stats behind this (`outcome`, `replyHash`, `toolCalls`, `duplicateFetches`, `skillsUsed`, `gate`, `delegated`) are recorded on each run in `scheduled-task-runs.json`.

**Input**, per task:
- its description, directive and gate;
- its runs since the last change;
- the text and resources of the skills those runs used;
- the latest run's tool calls, from the tool-call log;
- its last three saved reports;
- wisps its runs already made.

**What the LLM proposes**, any of:
- a rewrite of one of those skills (body only; resources kept; never a code-owned skill);
- a new directive, e.g. with a skip-list of already-judged ids;
- a new wisp for the fixed fetch steps, attached **provisional** with its shape hash so its own runs validate it;
- a gate on a wisp.

A gate is switched on only when its wisp is valid and known to only read, and the task has no gate the user set (see [Scheduled-task gates](wisps.md#scheduled-task-gates-848)). A valid wisp that may write is recorded as a suggestion for the user. A gate the user couldn't act on is only logged, and the task stays up for review. That covers a missing or invalid wisp, or the user's own gate already in place.

**Record:** each applied proposal adds a `ScheduledTaskOptimization` to the task's entry in `scheduled-task-runs.json` (the last 10 are kept). The entry holds:
- `at`;
- `changes`;
- `baselineMedianUsd`, the median before the change;
- `rationale`;
- `suggestedGate`.

The Usage tab shows the median before and since the change.

The change gate fingerprints the picked tasks' run counts and last runs, so the pass re-asks only after they run again. **Directive file:** `scheduled-task-efficiency.md`. Built-in fallback if not present. Requires the scheduled-task store and run history; the wisp and gate parts also need `ISavedWispRunner`. Enabled/disabled by `DreamOptions.ScheduledTaskEfficiencyEnabled`.

### Action-rule suggestions

Issue #880. This pass runs right after scheduled-task efficiency. It reads the approval gate's audit (`action-gate/audit.jsonl`, see [action-gate-approvals.md](../design/action-gate-approvals.md)) and proposes autonomy rules from the user's repeated decisions. It is deterministic: no LLM call. It reads the rules (`IActionRuleSource`) only to skip what they already cover, and **never writes a rule**. The user adopts a suggestion by asking for it, so `set_action_rule`'s direct-turn guard still decides.

**Counting** (`ActionRuleSuggestionAnalyzer`):
- Each action's lines collapse to one final outcome. An approval counts as approved even if its run then failed; otherwise the outcome is rejected or expired. Undecided actions and `reused` lines are ignored, so each action counts once.
- Only actions decided inside `ActionRuleSuggestionWindow` (14 days) count. The window applies to the deciding line, so an action approved before the window and executed inside it doesn't count.
- Only decisions made after the rule now in force was set (`ActionRule.CreatedAt`) count. Adopting `ask` → `if-asked` doesn't lead straight to an `auto` suggestion from the same approvals.
- An approval the user edited first, or tried to (`editedBy` on any of its lines), blocks loosening, and counts as an approval for the `never` rows.
- Decisions are grouped by tool, target and origin and judged against the rule that applies now:

| Pattern | Suggestion |
|---|---|
| ≥ `ActionRuleSuggestionMinApprovals` (5) approvals, none rejected, current level `if-asked` or `ask` | one step looser: `ask` → `if-asked` for chat turns and their subagents; `ask` → `auto` for other origins; `if-asked` → `auto` |
| ≥ `ActionRuleSuggestionMinRejections` (3) rejections, none approved | `never` |
| ≥ `ActionRuleSuggestionMinExpirations` (3) expiries from scheduled, A2A or background runs, none approved | `never` for that origin; names the scheduled task most of them came from and offers "or turn that task off" |
| approvals and rejections mixed | nothing |

The rule is scoped narrowly: `tool` = the tool, `server` = the target when it is an MCP server (a scheduled-task change gives a tool-only rule), `origins` = [the origin]. Its id is a hash of the pattern and the suggested level, so the same pattern always has the same id.

**Delivery.** New suggestions go out together in one message on the `scheduled` session (channel `action-rule-suggestions`), recorded with `RecordBroadcastReplyAsync`. It goes to `scheduled`, where the user's own scheduled tasks report, and not to `scheduled-system`, because the default (Simple) chat view hides `scheduled-system` and a suggestion counts as offered once sent. The message says nothing was changed. Each suggestion gives the counts, the window, the last three calls, the exact rule, and its id. If publishing fails, nothing is recorded as offered and the next cycle tries again. `list_action_rules` lists open suggestions with their `set_action_rule` arguments, so "yes, do that" works in any conversation. `dismiss_rule_suggestion` records a "no".

**Repeats.** `action-gate/rule-suggestions.json` keeps each suggestion's status:
- `open`: offered, not yet answered. It is re-sent only once `ActionRuleSuggestionRepeatAfter` (7 days) has passed **and** at least the threshold of new decisions came after the offer.
- `declined`: quiet for the suggestion window after the "no". After that, it needs the threshold of new decisions dated after the decline.
- `adopted`: the rules now give the suggested level or go further. If the user later removes the rule, it needs the threshold of new decisions since then.
- `lapsed`: an open suggestion whose pattern went away (aged out or turned mixed). It isn't listed, and is re-sent on the same terms as `open`.

If the file can't be read in full (bad JSON, an entry missing a field, an I/O error), the readable entries still list, but the pass offers nothing and `dismiss_rule_suggestion` refuses until it is fixed. Writing back only what could be read would erase the user's recorded "no"s.

**Window and retention.** The pass can only count what the audit keeps. When `ActionRuleSuggestionWindow` is longer than `LogRetentionMaxFileAge`, the dream logs a warning at startup and counts over the retention age instead. The defaults (14 and 30 days) fit.

Requires `IActionRuleSource`, `ActionRuleSuggestionStore`, `IMessagePublisher` and `AgentIdentity`; skipped when any is missing. Enabled/disabled by `DreamOptions.ActionRuleSuggestionsEnabled`. In Kubernetes, set the knobs with `agent.extraEnv`, e.g. `Dream__ActionRuleSuggestionsEnabled=false` or `Dream__ActionRuleSuggestionMinApprovals=8`.

### Task domain-rules check

Issue #910. Runs right after action-rule suggestions. A rule given during a scheduled task tends to land in that task's directive, where no other task, patrol or conversation sees it. This pass reads every recurring task's description, static `{TaskName}.md` file and stored directive, plus the skill index, and asks the model which lines are rules about a kind of work (which mail matters, how to file it, calendar conventions) rather than about this task's timing, order or report. Each finding names the task, quotes the text and names the skill it belongs in (an existing domain skill, or a new one).

Findings are checked in code: the task must exist, the quoted text must really be in it (whitespace aside), and the target must be an existing skill unless the model marks it new. The pass also lists, without an LLM, every `Requires` link and task `Skills` entry that names no skill.

**It only proposes.** New findings go out in one message on the `scheduled` session (channel `task-domain-rules`), saying nothing was changed; the user asks for the move. Each finding is posted once, and each broken link once while it stays broken (fixed links are forgotten, so a link that breaks again is reported again); `task-domain-rules-offered.json` in the profile directory keeps that state, capped at the 500 most recent findings. The pass keeps its own change gate on the tasks' text and the skill names, so an unchanged agent costs no LLM call; it is recorded only after everything the model found has been posted, so a failed post or findings past the 10-per-message cap are asked for again on the next cycle. **Directive file:** `task-domain-rules.md`, built-in fallback if not present. Requires the scheduled-task store, the skill store, `IMessagePublisher` and `AgentIdentity`. Enabled/disabled by `DreamOptions.TaskDomainRulesCheckEnabled`.

Skill consolidation, optimization and skill gap keep `Requires` links (see [skills.md](skills.md)): a merged skill requires what its sources did, links to a merged-away name are pointed at the merged skill, and the stale-skill prune keeps any skill something requires.

---

## Directive files

Each pass has a corresponding directive file on the agent data volume. If the file does not
exist, a built-in fallback directive is used. Custom files override the built-in prompts
entirely — write a complete replacement, not a diff.

| File | Pass | Purpose |
|---|---|---|
| `dream.md` | Memory consolidation + anti-pattern mining | How to merge, categorize, and anti-pattern mine |
| `skill-gap.md` | Skill gap detection | When to create skills from conversation patterns |
| `skill-dream.md` | Skill consolidation | How to merge, abstract, and cross-reference skills |
| `skill-optimize.md` | Skill optimization | How to improve skills from failure context |
| `pref-dream.md` | Preference inference | How to infer and record preferences |
| `mcp-skill-refresh-dream.md` | MCP skill refresh | How to reconcile a stale `mcp/{server}` skill with the live schemas |
| `scheduled-task-efficiency.md` | Scheduled-task efficiency | How to make a costly recurring task's runs cheaper |
| `task-domain-rules.md` | Task domain-rules check | Which rules in a scheduled task belong in a domain skill |

---

## Configuration

```csharp
public sealed class DreamOptions
{
    public bool Enabled { get; set; } = true;
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(4);

    // Directive file paths (relative to agent data path)
    public string DirectivePath { get; set; } = "dream.md";
    public string SkillDirectivePath { get; set; } = "skill-dream.md";
    public string SkillOptimizeDirectivePath { get; set; } = "skill-optimize.md";
    public string PreferenceDirectivePath { get; set; } = "pref-dream.md";
    public string SkillGapDirectivePath { get; set; } = "skill-gap.md";

    // Feature flags
    public bool PreferenceInferenceEnabled { get; set; } = true;
    public bool SkillGapEnabled { get; set; } = true;

    // Wisp tool drift (#647)
    public bool WispToolDriftEnabled { get; set; } = true;

    // MCP skill refresh (#615)
    public bool McpSkillRefreshEnabled { get; set; } = true;
    public string McpSkillRefreshDirectivePath { get; set; } = "mcp-skill-refresh-dream.md";
    public int McpSkillRefreshMaxPerCycle { get; set; } = 5;

    // Scheduled tasks (#848)
    public TimeSpan ScheduledWispSuccessLookback { get; set; } = TimeSpan.FromDays(35);
    public bool ScheduledTaskEfficiencyEnabled { get; set; } = true;
    public string ScheduledTaskEfficiencyDirectivePath { get; set; } = "scheduled-task-efficiency.md";
    public bool TaskDomainRulesCheckEnabled { get; set; } = true;          // #910
    public string TaskDomainRulesDirectivePath { get; set; } = "task-domain-rules.md";
    public double EfficiencyMinMedianCostUsd { get; set; } = 0.10;
    public int EfficiencyMinToolCalls { get; set; } = 15;
    public int EfficiencyMinRuns { get; set; } = 3;
    public int EfficiencyMaxTasksPerCycle { get; set; } = 3;

    // Action-rule suggestions (#880)
    public bool ActionRuleSuggestionsEnabled { get; set; } = true;
    public TimeSpan ActionRuleSuggestionWindow { get; set; } = TimeSpan.FromDays(14);   // capped at LogRetentionMaxFileAge
    public int ActionRuleSuggestionMinApprovals { get; set; } = 5;
    public int ActionRuleSuggestionMinRejections { get; set; } = 3;
    public int ActionRuleSuggestionMinExpirations { get; set; } = 3;
    public TimeSpan ActionRuleSuggestionRepeatAfter { get; set; } = TimeSpan.FromDays(7);

    // Change gate — skip a corpus-wide pass whose input has not moved
    public bool DreamPassChangeGateEnabled { get; set; } = true;
    public TimeSpan DreamPassMaxSkipInterval { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan TierRoutingReviewWindow { get; set; } = TimeSpan.FromDays(14);

    // Memory consolidation (Pass 1)
    public bool MemoryExactDuplicateFoldEnabled { get; set; } = true;
    public TimeSpan ConsolidationMinInterval { get; set; } = TimeSpan.FromHours(6);
    public bool MergeRepairEnabled { get; set; } = true;
    public int MergeRepairMaxPerCycle { get; set; } = 10;

    // Append-only JSONL log retention (Pass 0)
    public bool LogRetentionEnabled { get; set; } = true;
    public TimeSpan LogRetentionMaxFileAge { get; set; } = TimeSpan.FromDays(30);  // per-session dirs
    public int LogRetentionMaxFilesPerDirectory { get; set; } = 1000;              // per-session dirs
    public int LogRetentionMaxLinesPerFile { get; set; } = 50_000;                 // single-file logs
}
```

In Kubernetes these are bound from the `Dream` configuration section via the agent ConfigMap
(`Dream__LogRetentionEnabled`, `Dream__LogRetentionMaxFileAge`,
`Dream__LogRetentionMaxFilesPerDirectory`, `Dream__LogRetentionMaxLinesPerFile`), driven by the
`agent.logRetention.*` Helm values. The Helm chart ships tighter, traffic-sized values than the
code defaults (`maxLinesPerFile: 10000` ≈ 11 MB for the wisp log at ~1.1 KB/line). Floor
`maxFileAge` at the widest dream query window (skill usage looks back 30 days) so age pruning
never starves a downstream pass.

---

## DI registration

```csharp
builder
    .WithMemory()              // ILongTermMemory — required
    .WithSkills()              // ISkillStore + ISkillUsageStore — required for skill passes
    .WithConversationLog()     // IConversationLog — required for gap detection + preference inference
    .WithFeedback()            // IFeedbackStore — required for optimization + anti-pattern mining
    .WithDreaming(opts =>
    {
        opts.Interval = TimeSpan.FromHours(2);   // run more frequently
        opts.SkillGapEnabled = false;            // disable gap detection
    });
```

Each optional dependency is injected with a `? = null` default. The dream service degrades
gracefully — passes that need a missing service are simply skipped.

---

## Is any of this working?

The dream service's own log lines report what each pass *did* — "12 merged, 8 archived" — and
they report exactly that whether the merges were good or catastrophic. Nothing in this document
tells you whether the corpus is converging, whether provenance still resolves, or whether
anything was destroyed that should not have been.

The [memory audit](memory-audit) answers those questions. It runs on its own schedule, walks the
memory files rather than asking the store, and keeps a trend file with a 400-day retention so a
slow loss is visible long after the logs that carried it have aged out. Two hooks in this service
exist for it:

- A merge the coverage check refuses now stamps its sources with `consolidationRejectedCluster`
  and `consolidationRejectedAt`, so "the same cluster is rejected every cycle forever" is
  observable on disk rather than only in a log line inside Loki's retention window.
- `RunMemoryConsolidationPassAsync` skips entirely while
  `memory-audit/consolidation-paused.json` exists. The audit writes that file, opt-in, when it
  finds entries hard-deleted outside the retention purge. Only consolidation stops; mining,
  extraction and the retention sweeps keep running.

## LLM response format

All passes use a JSON response contract. The dream service extracts the outermost JSON object
from the LLM response, tolerating DeepSeek-style `<think>...</think>` reasoning blocks and
prose preamble.

**Memory consolidation / preference inference:**
```json
{
  "toDelete": ["id1", "id2"],
  "toSave": [
    {
      "content": "...",
      "category": "user-preferences/timezone",
      "tags": ["timezone"],
      "sourceIds": ["id1", "id2"]
    }
  ]
}
```

Temporal fields (`CreatedAt`, `LastSeenAt`, `ReinforcementCount`) and subject-time
metadata are not part of the LLM response — they are computed by the host from the
source entries listed in `sourceIds`. The LLM is given these values as context on
input but does not emit them on output.

**Skill consolidation / optimization:**
```json
{
  "toDelete": ["skill-name-1"],
  "toSave": [
    {
      "name": "mcp/guide",
      "summary": "Choose between MCP email, calendar, and weather tools",
      "content": "...",
      "sourceNames": ["skill-name-1"],
      "seeAlso": ["mcp/email", "mcp/calendar"]
    }
  ]
}
```

**Skill gap detection:**
```json
{
  "toSave": [
    {
      "name": "summarize-emails",
      "summary": "Summarize an inbox digest into key action items",
      "content": "..."
    }
  ]
}
```

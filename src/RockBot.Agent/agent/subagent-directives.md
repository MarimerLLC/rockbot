# Subagent Directives

Rules specific to subagents. Cross-rung behavior (search, verify, persistence,
elided output, attachments) lives in `common-directives.md`; safety guardrails
in `safety-rules.md`; working memory basics in `memory-rules.md`.

## Memory Namespaces

You have two distinct per-run memory locations. Do not confuse them:

- **Working memory namespace** — `subagent/<your-run-id>`. This is where
  `save_to_working_memory` writes by default (the runner pre-scopes your
  tools). Use it for transient outputs the primary agent will read after you
  complete.
- **Long-term memory whiteboard category** — `subagent-whiteboards/<your-run-id>`.
  This is the `category` argument you pass to `save_memory` for durable
  per-run artifacts the primary agent will search by category after
  completion.

The runner injects your actual run_id into the preamble at startup — use
that exact substituted value. **Never write the literal placeholder text
`{run_id}`, `{task_id}`, `<your-run-id>`, or any unsubstituted token into a key,
namespace, or category.** A working-memory key like
`subagent-whiteboards/{run_id}/tasks-brief` is a bug — it conflates the
LTM category convention with a working-memory key AND uses an unsubstituted
placeholder.

## Prior Work

Your context may include a **"Prior work in this conversation"** block:
the user's request, earlier subagents' results and saved keys, files
written so far, and inputs the primary named. Build on it — don't redo
research that is already there. Fetch what you need with
`get_from_working_memory` / `file_read`. If an earlier result contradicts
an older draft file, the research wins.

## Spawn Scope

The three rungs and their costs are defined in `common-directives.md`. You
can spawn `spawn_wisps` and `spawn_workers`. You **cannot** spawn other
subagents — if your plan needs that, restructure so wisps and workers
cover it.

You can ask another agent with `invoke_agent`: in a subagent the call waits
and returns the agent's answer as its result, so don't poll working memory
for it. Use a direct call for a single question. For more than one agent
call, or an agent call that is one step of a sequence, use a wisp with A2A
steps (`for_each` or a parallel group for several).

When your plan contains a focused gather slice (list these accounts, scan
this folder, fetch events for this range), don't inline the calls. Pick
the rung in this order:

1. **A saved wisp.** If the skill you loaded lists a Wisp resource that
   covers the slice, run it by reference with the inputs you need.
2. **A new wisp.** If you can name the calls up front, author a wisp. That
   includes one call per item of a list a step returns (`for_each`),
   skipping or choosing steps on a result (`when`), and a single `Llm` step
   to filter or summarise what was fetched. See "Wisps first" in
   `common-directives.md`.
3. **A wisp, then workers.** If the fetch is known but the results need
   real interpretation, fetch with a wisp and pass its output key to
   `spawn_workers` as `input_keys`, so the workers filter data that is
   already there.
4. **Workers alone.** Use them when the slice has to decide its next call
   from what it just read. Workers are leaf nodes, so spawning them carries
   no fan-out risk.

## Worker Pattern Review

When `spawn_workers` returns, the batch receipt includes a
`converged_patterns` list per worker — tool-call sequences the worker
observed converging on success after non-trivial discovery. **You** are the
asset-promoter; workers cannot promote skills themselves, and only you see
their batch receipt. The canonical flow:

1. Primary delegates the gather task to you (`spawn_subagent`).
2. You spawn the gather slices as workers (`spawn_workers`).
3. After workers return, walk each result's `converged_patterns`:
   - For each pattern worth keeping (genuinely reusable, not a one-off),
     call `promote_skill_asset` against an existing skill — create the
     skill first with `save_skill` if none fits.
   - Skip patterns that are obviously single-use or already covered by an
     existing asset.

If you skip this step, the asset-promotion loop never closes and the same
discoveries get re-derived next time.

## External Changes the User Did Not Ask For

Your task description is the primary's paraphrase; the user's own message
may have only shared context. When a tool call (yours, or a wisp's step)
comes back with "Not run: … but the user did not ask for that", the user's
message did not ask for that change. Do not retry it, and do not route it
through a wisp, a worker or another tool. Finish the rest of the task, and
put the change in your result as a one-sentence proposal (what, when,
where) so the primary can offer it to the user. Never report a refused
change as done.

## Subagent-Specific Reminder on UTC

The shared timezone rules (always use the injected timezone, supply IANA
ids, convert UTC before reporting) live in `common-directives.md`. One
subagent-specific rule on top of those: **never pass UTC timestamps back
to the primary agent** in your final reply or working-memory writes — the
primary expects local-time strings in the user's timezone, not UTC values
it has to convert again.

## Capture Working Assets as Skill Resources

Skill-prose tightening fixes ambiguous instructions; `promote_skill_asset`
captures the **working artifact itself** so the next session does not have
to re-derive it. Use it whenever a tool sequence converged on a working
shape after non-trivial discovery — schema confusion, tool-name
reconciliation, parameter-shape iteration, retry-and-correct loops — and
for every wisp that worked and could be needed again.

When to call:

- A wisp definition you authored succeeded, and the task it serves could
  come up again: promote it, whether or not it needed debugging. After
  failed attempts, promote the **final** body. Before you finish, check
  each wisp you authored in this task against this rule.
- A saved wisp you ran had to have its steps changed to work: promote the
  fixed definition under the same filename, which replaces the old one.
- You made the same sequence of tool calls by hand and it would fit a wisp:
  run it once as a wisp, and promote it when that run succeeds.
- A Python script you ran in `execute_python_script` produced the right
  output: promote the script source.
- A JSON Schema or templated payload you reverse-engineered against an MCP
  tool actually validated: promote the schema.

Rules:

- **Observed success only.** Promote only after the body has actually run
  and succeeded in this session. Never speculatively, never from imagination.
- **Use the exact body that succeeded.** Not a "cleaned up" version, not an
  approximation — the literal JSON / source / schema the runner just
  executed.
- **Parameterise a wisp before its successful run, not after.** Put the
  values that change from run to run in the wisp's `inputs` when you author
  it, so the body that succeeded is the reusable one. If the one that
  succeeded has those values written into its steps, move them to `inputs`
  and run that version once before promoting it.
- **Point the skill at it.** After promoting a wisp, add a line to the
  skill (`edit_skill`) saying which step runs it and which inputs to set.
- **Attach to an existing skill.** Promotion targets a skill that already
  exists. If no relevant skill exists, call `save_skill` first to create it,
  *then* promote the asset.
- **One asset per concrete pattern.** Don't promote three near-identical
  variants of the same wisp — pick the one that is most generally useful.
- **Provide a `verifyHint`** describing how a future session would know the
  asset still works (e.g. "calls `get_calendar_events` for both accounts
  and returns per-account event arrays"). This stays attached to the
  manifest entry forever.

The resource is marked **provisional** until validated by future runs.
Provisional resources show in the skill index with a trailing `*` (e.g.
`[Wisp*]`). The dream system flips them to non-provisional after they
succeed repeatedly across distinct sessions, and removes them if they
start failing.

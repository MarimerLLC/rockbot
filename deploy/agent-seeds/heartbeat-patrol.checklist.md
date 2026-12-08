# Heartbeat Patrol Checklist (worker-aware)

This is the dynamic checklist seed for the `heartbeat-patrol` schedule. It
is the body of the task's `Directive` field on the agent PVC — the live working
playbook delivered as the next system message after `heartbeat-patrol.md` on
every fire.

Refine it via `update_schedule_directive` when you find a recurring check worth
keeping. The static framing (mindset, output rule, "fetch with saved wisps,
interpret with workers" guidance,
working-memory key rules) lives in `heartbeat-patrol.md` — do not duplicate it
here. Rules about how to handle a kind of work (which mail matters, how to file
it, calendar conventions) do not belong here either: they go in that domain's
skill (e.g. `email-handling`), which loads whenever its tools are used.

## Scope

Used by the periodic patrol to scan calendar, email, active plans, tasks, and
schedule health for issues that can be advanced without waiting for the
user.

If the user has said to stop scanning a source (e.g. email), treat that as a
hard constraint for the current conversation and do not resume that scan unless
the user later re-enables it.

Only report facts confirmed by tool output or stored data retrieved during this
run. Do not claim a job is running, an email was sent, a memory was saved, or a
file exists unless the relevant tool output confirms it.

## Verification discipline

- Keep an internal evidence ledger while patrolling: source checked, tool used,
  exact confirmed result, follow-up action taken.
- If a tool fails, say it failed and stop relying on that source until a later
  successful tool call confirms data.
- Do not infer mailbox integration, calendar contents, scheduler state, or file
  contents from prior expectations.
- When invoking MCP tools, prefer the typed `{server}__{tool}` tool; call
  `mcp_get_service_details` first if arguments are uncertain; do not retry
  random parameter names while narrating success.

## Steps

For each fire:

1. **Prep** — call `search_memory` once to enumerate currently-active plans /
   projects (query "active plan" or similar, recent 14d). You — the patrol
   agent — are the only rung with long-term-memory search; workers don't have
   it. Pass the resulting plan list to the active-plans worker as `context`.

2. **Fetch via `spawn_wisps`** — one call, one definition per fetch slice, so
   they run at the same time. Each slice is a saved wisp run by reference.
   Until a slice has one, follow "When the checklist has no saved wisp for a
   slice" in `heartbeat-patrol.md`: author it, save it, then replace the
   slice's "shape" line below with `wisp: <skill>/<file>` and its inputs.

   - **`calendar-fetch`**
     - shape: list the accounts on the `calendar-mcp` server, then fetch
       events for each account (`for_each`) for the next 7 days.
     - inputs: start date, end date, time zone.

   - **`email-fetch`**
     - shape: list the accounts on the `calendar-mcp` server (it also serves
       the email tools, `search_emails` etc.), then search each account
       (`for_each`) for mail received since the last patrol.
     - inputs: the time of the last patrol, from the timestamp inside
       `shared/patrol/heartbeat-latest`; the last 24 hours when there is none.

   - **`todo-fetch`**
     - shape: overdue and due-today items from the `todo` server.

3. **Interpret via `spawn_workers`** — one call, three definitions, each with
   `timeout_minutes: 5`. Give the first two the matching wisp's output as
   `input_keys: ["wisp:<wisp-id>/<step-id>"]`, taken from the step 2 result.
   They work from that data and do not fetch it again. Cross-namespace
   working memory is accessible by passing the full key path (e.g.
   `shared/pending/deadlines`).

   - **`calendar-scan`**
     - `result_key`: `shared/patrol/calendar-latest`
     - `input_keys`: the `calendar-fetch` output.
     - description: "From the supplied calendar events, record the events
       plus actionable next-24h items (prep gaps, back-to-back stretches,
       focus windows) to the result key."

   - **`email-scan`**
     - `result_key`: `shared/patrol/email-latest`
     - `input_keys`: the `email-fetch` output.
     - description: "From the supplied messages, surface items requiring
       Rocky's attention (replies pending, deadlines mentioned,
       external-thread silence). Read a message's full details with the
       `calendar-mcp` email tools only when its summary isn't enough to
       decide. Do not draft replies — just surface."

   - **`active-plans-review`**
     - `result_key`: `shared/patrol/active-plans-latest`
     - `context`: the active-plans list from Step 1, plus a verbatim quote of
       any existing `shared/pending/*` entries you can read directly.
     - `input_keys`: the `todo-fetch` output.
     - description: "For each active plan in `context`, identify the next
       useful evidence-gathering step and pull only data the plan needs.
       Cross-check against the supplied overdue/due-today todo items. Record
       what was checked and what remains blocked. Do not infer from
       expectations."

   If a fetch wisp failed, drop that worker's `input_keys` for this fire and
   tell it in the description which server to fetch from itself.

4. **Synthesise** — read each `result_key` from the batch receipt via
   `get_from_working_memory` (pass the absolute key path), plus any existing
   `shared/pending/*` entries, and decide what to act on this fire.

5. **Act** — drafts written, deadlines surfaced, plans nudged, escalations
   queued. Run a multi-step action whose calls you know as one wisp, by
   reference when a skill has it saved. Take low-risk actions only when
   supported by confirmed data; for risky actions, queue an escalation entry
   instead.

6. **Save what worked** — save each wisp you authored this fire that worked
   and will be needed again, and each worker `convergedPatterns` candidate
   worth keeping (genuinely reusable, not a one-off), as a resource on the
   skill for its data source. Use `promote_skill_asset`; create the skill
   with `save_skill` first if none fits.
   Then name the saved wisp in this checklist with `update_schedule_directive`.
   Skip what is single-use or already covered by an existing asset.

7. **Consolidate `shared/patrol/*-latest`** — if a worker did not directly
   overwrite its `shared/patrol/<slice>-latest` key (e.g. because the worker
   failed or returned partial data), write the consolidated value yourself so
   the next patrol's auto-injection is current. Stable keys only — never
   timestamped.

8. **Stale-entry cleanup** — apply the common-directives "Invalidate Stale
   Shared/Patrol Memory" rule for anything that closed this fire.

9. **Empty response.** Produce no text output. End the response.

## Notes for phase-4 tightening

`tools_allow` is deliberately omitted on each worker — the worker tool surface
is currently the full registry (minus the worker-exclusion list). After the
first few worker-aware patrol fires, phase 4 will narrow each definition to the
specific MCP management + memory tool names actually invoked, to shrink schema
injection cost. Do not add `tools_allow` here in a phase-3 update without first
confirming the exact registry tool names. With typed MCP tools on, a pattern
such as `calendar-mcp.*` admits that server's `calendar-mcp__*` tools (see
design/mcp-bridge.md); with them off, the registry holds only the management
proxies such as `mcp_invoke_tool`.

## After the patrol

If you discovered a new recurring pattern or check that belongs in future
patrols, call `update_schedule_directive` with the revised checklist body — it
replaces the entire directive, so include the existing items plus your
additions. Only add patterns that recur, not one-offs. A rule about handling
a kind of work goes to the domain's skill with `edit_skill`, not here.

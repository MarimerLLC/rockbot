---
title: Wisps
nav_order: 10
---

# Wisps

Wisps are a **lightweight execution tier** for procedural, multi-step tasks that don't
require full agent context. Where subagents receive the complete `AgentContextBuilder`
pipeline (soul, directives, memory recall, skill index, knowledge graph) on every LLM
round-trip, wisps are harness-supervised pipelines that execute steps with minimal (or
zero) LLM involvement.

**Token savings:** A 5-step subagent task consumes ~60-80K input tokens. The same
workflow as a wisp costs ~2-12K tokens or less, because direct steps bypass the LLM
entirely and LLM steps receive only a tightly-scoped prompt.

---

## When to use wisps vs. subagents

| Wisps | Subagents |
|-------|-----------|
| Steps are known in advance | Task requires discovery/improvisation |
| Mostly tool calls with known parameters | Heavy judgment or multi-turn reasoning |
| Data pipelines: fetch → transform → output | Open-ended research or analysis |
| 2-12K tokens total | 60-80K tokens acceptable |

**Rule of thumb:** If you can write out the exact steps and parameters in advance,
use a wisp. If the task requires exploration or adaptation, use a subagent.

---

## Architecture

```
Calling agent (primary or subagent)
┌─────────────────────────────────────────────────────────┐
│                                                         │
│  LLM calls spawn_wisps(definitions: [{ ... }])          │
│     │                                                   │
│     ▼                                                   │
│  SpawnWispsExecutor.ExecuteAsync()                      │
│     │  Parses WispDefinition[] from JSON                │
│     │  Generates batch ID + per-wisp IDs                │
│     │  Runs wisps concurrently (semaphore-gated)        │
│     │                                                   │
│     ▼                                                   │
│  WispExecutor.ExecuteAsync()                            │
│     │  For each step (a parallel group's members run    │
│     │  together, then the next step starts):            │
│     │    ├── Direct: GatewayRouter → IToolExecutor      │
│     │    │   (zero LLM tokens)                          │
│     │    ├── Set: computes 'value' (no tool, no LLM)    │
│     │    └── Llm: AgentLoopRunner.RunAsync()            │
│     │        (minimal context, Low tier)                │
│     │                                                   │
│     ▼                                                   │
│  Returns WispExecutionResult (synchronous)              │
│     │  Per-step success/failure + content                │
│     │  Failure classification (structural/external/…)    │
│     │  Working memory namespace for detailed output      │
│                                                         │
│  [calling agent receives structured result immediately]  │
└─────────────────────────────────────────────────────────┘
```

Unlike subagents (which are asynchronous — they return a task ID and deliver results
later via messaging), wisps are **synchronous**. The calling agent blocks until all
steps complete and receives the full result in the tool response.

That holds for agent calls too. In the primary conversation, `invoke_agent` returns once the
task is dispatched and the agent's answer arrives later as a new turn (a subagent's direct
call waits, like a wisp's; see [A2A](a2a.md#where-the-answer-returns)). A wisp runs with
`A2AInlineResultContext` set, so an A2A step (and an `invoke_agent` call made by one of its
LLM steps) waits for the answer, up to the step's `timeout_minutes`, and returns it as the
step's result. Such a call is exempt from `invoke_agent`'s one-pending-task-per-session
guard, so a wisp can call agents in several steps, and sibling wisps can each call one. A
failed A2A step says whether the agent reported a failure, nobody answered in time, or
RockBot cancelled the call; a failed wisp's result also lists the steps it never reached.

**Concurrent agent calls (#914).** An A2A step may use `for_each` and may be a `parallel`
group member, and a group may hold several Llm members that call `invoke_agent`. Each call
gets its own task id and waits on its own completion, and the wisp's `A2ADispatchScope`
records them all, so aborting the wisp cancels every one in flight. There is no separate
per-agent cap: fan-out is opt-in (`concurrency` defaults to 1) and bounded by
`ForEachMaxConcurrency` (4) or `ParallelMaxConcurrency` (4) per step, so one batch has at most
`MaxConcurrentWisps` (10) × 4 agent calls from such steps in flight. When several of those
agents ask for input (InputRequired), `InputRequiredHandler` runs one round per session at a
time, so the synthetic question/answer turns don't interleave in the session's conversation;
rounds for different sessions don't wait on each other. A round that waits still counts
against its task's timeout (log: `InputRequired round for task <id> waited <n>s for another
round on session <s>`). The step the round runs for shows the wait on its card and plan text
while it runs (#948; see [Live activity in the UI](#live-activity-in-the-ui-933)).

---

## Step modes

### Direct mode

The harness invokes a tool with the exact parameters provided in the step definition.
No LLM is involved — zero token cost. Use for all deterministic operations where you
know the tool name, server, and parameters in advance.

### Set mode

The harness computes a value from earlier steps: no tool, no LLM (#899). See
[Derived values](#derived-values-set-steps).

### Iterated direct steps (`for_each`)

A direct step can run once per element of a JSON array that an earlier step returned
(#779). The harness does the iterating, so a data-dependent fan-out (search mail, then
fetch each message) costs zero LLM tokens instead of an LLM step making N tool calls or
a subagent.

```json
{
  "id": "fetch",
  "mode": "Direct",
  "gateway": "Mcp",
  "tool": "mail__get_message",
  "for_each": "{{steps.search.result.messages}}",
  "as": "msg",
  "params": { "accountId": "{{msg.accountId}}", "messageId": "{{msg.id}}" },
  "max_items": 25,
  "concurrency": 4,
  "on_item_failure": "continue"
}
```

| Field | Default | Meaning |
|-------|---------|---------|
| `for_each` | — | One `{{steps.<id>.result[.path]}}` template naming an earlier step; must resolve to a JSON array |
| `as` | — | Alias for the element: `{{msg}}` / `{{msg.id}}` alongside `{{item}}` / `{{item.id}}` |
| `max_items` | `ForEachDefaultMaxItems` (25) | Most elements allowed, clamped to `ForEachMaxItemsCeiling` (100). A longer list fails the step (Data) before any element runs |
| `concurrency` | 1 | Elements in flight at once, clamped to `ForEachMaxConcurrency` (4) |
| `on_item_failure` | `abort` | `abort` stops launching elements at the first failure and fails the step; `continue` runs the rest and succeeds if at least one element succeeded |
| `carry` | — | Keeps each source element in its result entry as `"source"`: `true` for the whole element, or a list of its field names. See [Chained fan-out](#chained-fan-out) |

- `ForEachStepValidator`'s checks run for every step before the wisp's first step (#899), so
  a malformed `for_each` fails the wisp with nothing run.
- Validation, MCP resolution, the schema check, pre-flight fills and auto-correction run
  once, on the step as written; the `{{item...}}` placeholders don't change the params'
  keys. The step is then routed, gated by the consequential-action gate, and invoked per
  element.
- `for_each` works on Mcp, A2A, Script and Web direct steps (A2A since #914: one agent call
  per element, each waiting for its answer; `{{item}}` goes in `message` or `metadata`).
  `ForEachStepValidator` rejects it on an LLM or Set step. It also rejects a source that isn't
  an earlier step, a bad `as`, and the iteration fields or `{{item}}` (in params, message,
  metadata or prompt) on a step without `for_each`. All are Structural.
- A call that throws counts as a failed call of that item, so a failed write is still counted
  toward `WRITES FAILED`.
- Cancellation stops launching items, waits for the running ones, and fails the step with the
  items' outcomes and calls kept, so completed writes are still reported.
- Exceeding `max_items` fails rather than truncates: running the first N would leave the rest
  undone while the step read as complete.
- An empty array succeeds with `[]` and makes no calls.
- Under `abort`, elements already running finish (their writes happened and are reported);
  elements not yet started are marked skipped.
- The elements run inside the one wisp, which already holds a batch slot, so a batch has at
  most `MaxConcurrentWisps × ForEachMaxConcurrency` element calls in flight.
  `WispDispatchCircuitBreaker` counts wisp dispatches; elements don't add to it.
- One call per element per step. For several calls per element, chain a second `for_each`
  over this step's result: see [Chained fan-out](#chained-fan-out). A loop inside a loop is
  iterated by the parent agent across `spawn_wisps` batches.

### LLM mode

A lightweight LLM receives a tightly-scoped prompt (wisp directives + step instruction
+ data from prior steps) and makes tool calls. The wisp LLM has **no agent context** —
no soul, no memory, no conversation history, no skill index, no directives. It receives
only:

- ~200-token wisp directives (execute steps, call only listed tools, stop on error)
- The step prompt (provided by the calling agent)
- Data from `input_from` (injected into the prompt or chunked into working memory)
- **Auto-injected prior step results** — when `input_from` is not specified, all prior
  successful step outputs are automatically appended under a `## Prior Step Results`
  section (truncated to 4K chars per step, with full content available in working memory)
- Current date/time and timezone (injected by `AgentLoopRunner`)
- A scoped tool set (see Tool scoping below)

The LLM step always runs at `ModelTier.Low` with no follow-up pass and no completion
evaluator.

---

## Gateways

Direct mode steps route through one of four gateway types, each mapping to a specific
registered tool:

| Gateway | Registered tool | Required fields |
|---------|----------------|-----------------|
| `Mcp` | the typed `{server}__{tool}` wrapper, else `mcp_invoke_tool` | `tool` (typed name), or `server` + `tool`; `params` |
| `A2A` | `invoke_agent` | `agent`, `skill`, `message` |
| `Script` | `execute_{language}_script` | `params.script` |
| `Web` | `web_search` or `web_browse` | `tool`, `params` |

The `GatewayRouter` builds the correct `ToolInvokeRequest` arguments for each gateway
type.

**MCP steps use typed tools (#647).** A step names its tool by the typed name from the
agent's tool list (`"tool": "ms365__search_emails"`), or by `server` plus the server's own
tool name (`"server": "ms365", "tool": "search_emails"`). `WispExecutor` resolves either
form through `IMcpToolDirectory`; typed names are looked up, never parsed. `spawn_wisps`
rewrites the shorthand to `server` + `tool` before hashing, so both forms of the same wisp
share a definition hash and shape hash.

- A tool with a typed wrapper is called through the wrapper with its own arguments:
  `ms365__search_emails({ ... })`. In pinned and lazy mode the wrapper isn't in the
  registry, so the directory supplies its executor.
- A tool with no wrapper (a name over 64 characters, a sanitised-name collision, every
  tier `Off`), or one the directory doesn't know yet, falls back to
  `mcp_invoke_tool({ server_name: "ms365", tool_name: "search_emails", arguments: { ... } })`.
- A shorthand name that doesn't resolve within `McpReadinessWait` fails as a Structural
  authoring error.

Both paths end in `McpManagementExecutor.InvokeDownstreamAsync`, so recovery, elicitation
and pinning behave the same.

---

## Tool scoping

LLM steps can only call tools that are explicitly in scope. The tool set is built from:

1. All tools the **direct steps** call. An MCP step contributes its typed tool
   (`calendar-mcp__get_calendar_events`), with that tool's own schema. `mcp_invoke_tool`
   joins only when a referenced MCP tool has no typed wrapper.
2. Entries in the top-level **`tools`** array (for tools only LLM steps need): a registry
   tool name (`web_browse`), a typed MCP tool name, or an MCP server name, which brings in
   all of that server's typed tools.
3. **Working memory tools** (`GetFromWorkingMemory`, `SearchWorkingMemory`, etc.) —
   always available

This prevents the LLM from calling tools the wisp definition didn't anticipate.

The small wisp model gets MCP tools typed, never just the generic `mcp_invoke_tool`. #618's
measurements put weak models at 0–25% first-call correctness on the generic tool against
90–100% on typed ones. Wisp tools are caller-scoped (`ICallerScopedTool`), so the agent
loop keeps them even though LLM steps run at `ModelTier.Low`, which isn't eager. For the same
reason the run gets no MCP orientation.

### Tool drift

When a wisp is attached to a skill as a `Wisp` resource, the manifest entry records the
fingerprint of each MCP tool it calls, in `ToolFingerprints`, keyed `server/tool`. Every
attach path records it: eager promotion, the dream wisp-success promotion,
`promote_skill_asset` and repair-ticket attaches.

The dream service's wisp tool drift pass (`Dream:WispToolDriftEnabled`, no LLM call) compares
each validated wisp's fingerprints with the live tools:
- A tool whose fingerprint moved, or which is gone from a server the agent has indexed,
  sends the wisp back to provisional.
- The pass tags the description `[tool changed: server/tool]` and restarts the validation
  window (`CreatedAt`).
- The provisional validation pass re-promotes the wisp only after successes on the new
  surface, and then re-records the fingerprints.
- Unknown tools (server not indexed, fingerprint unavailable) are skipped.

---

## Data flow

### Step output storage

Every step's output is **always** written to working memory at
`wisp/{wispId}/{stepId}/output` (60-min TTL), regardless of whether `output_to` is set.
This ensures LLM steps can access prior step results via working memory tools.

A `for_each` step's output is a JSON array with one entry per element, in input order:

```json
[
  { "index": 0, "ok": true, "result": { "id": "m1", "subject": "..." } },
  { "index": 1, "ok": false, "error": "Message not found", "category": "Data" },
  { "index": 2, "ok": false, "skipped": true }
]
```

`result` is the call's output as its JSON value when it parses as JSON (objects, arrays,
numbers, booleans, null, strings), and a string otherwise. That array is the step's output
and its `output_to` file. It is written to `wisp/{wispId}/{stepId}/output` even when the step
fails. Items are not written to working memory one by one: `HybridCacheWorkingMemory` caps each
`wisp/{wispId}` namespace (`MaxEntriesPerNamespace`, default 50), and a large fan-out would
push out the aggregate and later steps' outputs.

### `output_to`

When present on any step (direct or LLM), the harness **additionally** writes the
step's result to a file on the shared volume:

- **Direct steps:** Tool response content is written to the file path
- **LLM steps:** LLM output text is written to the file path

### `input_from`

When present on a step, the harness resolves input data before the step executes:

- **Direct steps:** Template substitution in params (e.g., file path reference)
- **LLM steps:** The harness reads the file from the shared volume. Small content
  (≤8K chars) is injected directly into the prompt. Large content is chunked via
  `ContentChunker` into the wisp's working memory namespace, and the LLM receives
  an index table with chunk keys to retrieve via `GetFromWorkingMemory`.

When `input_from` is **not** specified on an LLM step, prior step results are
auto-injected (see LLM mode above).

### Template substitution

Step parameters, A2A messages, A2A `metadata` values (#914) and `input_from` support template
references to prior step outputs. A template in a metadata value sits inside a JSON string, so
what it inserts arrives as a string. An LLM step's `prompt` is not resolved: it gets prior results through `input_from` or
the auto-injected `## Prior Step Results` section.

- `{{steps.<id>.result}}` — Replaced with the step's output content
- `{{steps.<id>.result.a.b}}` — The value at that object path in the step's JSON output
- `{{steps.<id>.output_to}}` — Replaced with the step's `output_to` file path

In a `for_each` step, params (and an A2A step's message and metadata) also support:

- `{{item}}` / `{{item.a.b}}` — The current element, or a field inside it (object paths only)
- `{{<as>}}` / `{{<as>.a.b}}` — The same, under the step's `as` alias
- `{{item_index}}` — The element's zero-based position

`{{inputs.<name>}}` references are a separate, earlier pass: see [Inputs](#inputs).

Strings are inserted unwrapped; objects and arrays as their JSON text. A template that doesn't
resolve is left literal, so the downstream call fails visibly. All templates are resolved in one
pass, so text substituted from a step result or an element is never re-read as a template.

### Inputs

A wisp can carry named values in a top-level `inputs` object and reference them from its
steps (#899). A saved wisp keeps the values that change between runs in that one block, so
reusing it means changing `inputs`, not re-authoring step params.

```json
{
  "description": "Unread mail for one account",
  "inputs": { "account": "work", "max": 10, "labels": ["INBOX", "UNREAD"] },
  "steps": [
    { "id": "search", "mode": "Direct", "gateway": "Mcp", "tool": "mail__search",
      "params": { "accountId": "{{inputs.account}}", "limit": "{{inputs.max}}",
                  "labels": "{{inputs.labels}}", "query": "to:{{inputs.account}}@example.com" } }
  ]
}
```

- `{{inputs}}`, `{{inputs.<name>}}` and `{{inputs.<name>.a.b}}` (object paths only) are filled
  in `params` (and its `input` / `arguments` aliases), `metadata`, `message`, `prompt`,
  `input_from` and `output_to`. `tool`, `server`, `agent`, `skill` and `for_each` are not
  filled: they are the wisp's shape.
- A JSON string that is exactly one reference takes the input's JSON type, so `limit` above is
  the number `10` and `labels` is the array. Inside longer text a string is inserted as
  written, `null` as nothing, and anything else as its JSON text.
- `WispInputs.TryExpand` fills every reference once, at the top of `WispExecutor.ExecuteAsync`.
  A reference to an input or path that isn't there fails the wisp before any step runs
  (Structural). The failure is reported on the step that holds the reference and lists the
  inputs, or the fields of the object the path stopped at.
- Only values are filled. A reference in a property name is refused (Structural), and so is
  one in `tool`, `server`, `agent`, `skill`, `language`, `for_each`, `as` or
  `on_failure.skip_to`, before any step runs.
- A near miss is refused, not passed through: `{{ inputs.account }}` (spaces) or
  `{{inputs.list[0]}}` (an array index) is not a reference. So is a reference in the wisp's
  `tools` list, and a Script step whose whole `script` is a reference.
- An input can't be used to build a template: `{{steps.{{inputs.id}}.result}}` is refused.
- An `input_from` that holds a JSON object (params an LLM put in the wrong field) is filled as
  JSON, so it stays valid JSON.
- Input values are literal. A referenced value holding a `{{steps...}}`, `{{inputs...}}` or `{{item...}}`
  template, or one named by a `for_each` step's `as` alias in the same wisp, is refused, so
  substituted text is never re-read as a template.
- `inputs` must be a JSON object. An input no step references is not checked; one whose name
  has characters other than letters, digits, `_` and `-` can't be referenced.
- A Script step's `script` source is never filled, since a script may use `{{...}}` for its own
  template engine and a value spliced into code would not be escaped. Its other params are:
  give a script its inputs through `input_data` (`"input_data": "{{inputs}}"`), which the script
  reads from the `ROCKBOT_INPUT` environment variable.
- A wisp with no `inputs` that references one fails the same way, a Script step's `script`
  source again excepted.
- Params JSON that can't be read for filling (a duplicate property name) fails the wisp as
  Structural, on the step that holds it; it does not fail the rest of the batch.
- `inputs` can't be a `for_each` `as` alias.
- Hashes: the definition hash covers the input values, so the same wisp with the same inputs is
  the same call for retry detection and the dispatch circuit breaker. The shape hash covers the
  sorted input names only. Both leave `inputs` out when it is absent, so existing wisps keep
  their hashes.
- The execution log and `WispExecutionResult.Definition` keep the definition as authored, with
  its `inputs` and references.

A schedule gate's `{{last_run_at}}` and `{{last_run_date}}` are filled by the scheduler
before the wisp is parsed, so they can also appear inside an input's value.

### Conditions (`when`)

Any step, Direct or Llm, can carry a `when` guard (#899): a JSON condition the harness
evaluates before the step, with no LLM. False skips the step.

```json
{ "id": "close", "mode": "Direct", "gateway": "Mcp", "tool": "tickets__close", "params": { "id": "42" },
  "when": { "eq": ["{{steps.check.result.status}}", "resolved"] } }
```

There are no nested blocks: if/else is two steps with opposite guards, and a switch is one
step per case. The step list stays flat, so the hashes, validators and skip handling work as
they did.

| Operator | Argument | True when |
|----------|----------|-----------|
| `eq`, `ne` | `[a, b]` | The values are (not) equal |
| `gt`, `gte`, `lt`, `lte` | `[a, b]` | Two numbers, or two strings (ordinal), order that way |
| `in` | `[value, list]` | The list holds the value |
| `contains` | `[text or list, value]` | The text holds the text, or the list holds the value |
| `exists` | operand | It resolves and isn't `null` |
| `empty` | operand | It is `null`, blank text, `[]` or `{}` |
| `ran` | step id | That earlier step ran and succeeded |
| `and`, `or` | `[conditions]` | All / any are true |
| `not` | condition | It is false |

- An operand is a literal, or a string holding a template: `{{steps.<id>.result[.path]}}`, and
  on a `for_each` step `{{item[.path]}}`, its `as` alias or `{{item_index}}`. `{{inputs...}}` is
  filled beforehand like anywhere else. A string that is exactly one template has that value's
  JSON type; one with templates inside other text is text.
- Equality is JSON equality, except that a number and a numeric string compare by value, and a
  boolean and `"true"` / `"false"` do too: tools return counts and flags as text often enough.
  A step's output that isn't JSON is used as text, without the whitespace around it.
- Every step is checked before any step runs, whatever its guard will turn out to be: a
  malformed `for_each`, `when`, `value` or `save_as` on a step behind a false guard still fails
  the wisp. A guard skips a step's work, not its validation.
- `WispCondition.Validate` checks every guard before any step runs: an unknown operator, the
  wrong number of operands, a reference to a step that isn't earlier, or `{{item}}` on a step
  without `for_each` fails the wisp as Structural.
- At run time an operand that doesn't resolve fails the step (Data). It is never taken as
  false, since a write skipped by a typo would read as a wisp that succeeded. That covers a
  missing field, plain-text output where a path was asked for, and a step that was skipped or
  failed. Only `exists` and `ran` ask whether something is there. `and` / `or` go left to
  right and stop once the answer is known, so `{ "and": [ { "ran": "close" }, { "eq":
  ["{{steps.close.result.ok}}", true] } ] }` is false, not an error, when `close` didn't run.
- Anything in double braces in an operand must be a template a condition can read. A near
  miss (`{{steps.check.results.status}}`, `{{ item.id }}`, `{{steps.x.output_to}}`) is refused
  up front; it is never compared as the text it was written as.
- A skipped step's result is `WasSkipped` with `SkipReason` `when` (a step jumped over by
  `on_failure: skip_to` has `on_failure`). It counts as success for the wisp.
- A step that runs and uses `{{steps.<id>...}}` of a step its guard skipped fails
  (Structural), with the guard to add: `"when": { "ran": "<id>" }`. The same goes for a
  `for_each` whose source step was skipped, and for an `input_from` that names the skipped
  step's `output_to` file, which would otherwise be read as an earlier run left it. Nothing
  cascades silently.
- On a `for_each` step, a guard that reads the element is a filter, evaluated per element.
  A filtered element makes no call and is neither a success nor a failure:
  `{"index": 2, "ok": false, "skipped": true, "reason": "when"}`. A step whose guard kept
  nothing succeeds. `max_items` still counts the whole source list. A guard that doesn't read
  the element is evaluated once, before the source is resolved.
- A guard that reads the element is also checked once up front with the element left open
  (`WispCondition.IsFalseForEveryElement`). If it is already false, the step is skipped before
  its source is resolved, so one guard can both require the source step and filter:
  `{ "and": [ { "ran": "list" }, { "eq": ["{{item.unread}}", true] } ] }`.
- `exists` and `empty` (and `count` and `first` in a `value`) take one operand. A template
  wrapped in a one-element list is read as that operand. A list with no template in it is a
  literal list and is the operand itself, so `{ "count": "{{inputs.accounts}}" }` counts the
  accounts once the input is filled in.
- `on_failure` applies to a guard that can't be evaluated, as to any failed Direct step.
- Reporting: the batch result lists the steps skipped by `when` and the number of filtered
  elements per `for_each` step. The batch summary in working memory has `skippedByWhen` per
  wisp. `WispExecutionRecord.GuardSkippedSteps` holds the skipped step
  ids, and `WispIteratedStepSummary.Filtered` the filtered count; both are left out when empty.
- A schedule gate ignores the output of a `for_each` step whose guard filtered out every
  element: nothing was found.
- Hashes: `when` is in the definition hash and, re-serialized so spacing doesn't matter, in
  the shape hash. Both leave it out when absent.
- Not decided yet: a wisp with guards can succeed having run one branch only. The validation
  pass doesn't yet require every step to have run before promoting it.

### Derived values (`Set` steps)

A step with `"mode": "Set"` computes a value from earlier steps (#899). The harness does it:
no tool call, no consequential-action gate, no LLM. The value is the step's result, stored and
addressed like any other (`{{steps.<id>.result}}`, `wisp/{wispId}/{stepId}/output`).

```json
{ "id": "n", "mode": "Set", "value": { "count": "{{steps.search.result.messages}}" } }
```

Each step is assigned once, when it runs. There are no mutable variables: nothing is
reassigned, so a `for_each` running elements concurrently has nothing to race on, and a failed
step's inputs can still be traced to the steps that produced them.

| `value` | Result |
|---------|--------|
| A literal | Itself. A string that is exactly one template has that value's JSON type; templates inside other text give text |
| An object or array | Built member by member, each member a value in turn |
| `{ "count": x }` | The size of a list, an object or text; 0 for `null`. Of a `for_each` result it is the number of elements, failed, skipped and filtered ones included |
| `{ "first": list }` | The first element, or `null` for an empty list |
| `{ "coalesce": [a, b, ...] }` | The first that resolves and isn't `null`; `null` if none does |
| Any `when` operator | `true` or `false` |

- An object with exactly one member named as an operator is that operator; any other object
  is a literal.
- Operators don't nest inside a comparison's operands, in a `value` or a `when`:
  `{ "gt": [{ "count": ... }, 0] }` is refused up front. Compute the count in one Set step and
  compare `{{steps.<id>.result}}`.
- A template that doesn't resolve fails the step (Data), as in a condition. `coalesce` is the
  exception, by design: it passes over an operand whose template doesn't resolve, including a
  step a guard skipped. An operator given the wrong kind of value (`first` of text) still
  fails, inside `coalesce` too. So does a condition operator whose template doesn't resolve:
  put `ran` first in it (`{ "and": [ { "ran": "then" }, { "eq": [...] } ] }`).
- A template in a property name of an object `value` is refused: only values are computed. That is how the two branches of an if/else rejoin:
  `{ "coalesce": ["{{steps.then.result}}", "{{steps.else.result}}"] }`.
- `WispValue.Validate` checks every Set step before any step runs: a missing `value`, call
  fields a Set step doesn't take (`gateway`, `tool`, `params`, `prompt`, ...), a template that
  isn't one, a reference to a step that isn't earlier. A `value` on a step that isn't a Set
  step is refused too. All Structural.
- The result text, which templates insert into params and messages, is the value as JSON, the
  bare text of a string, or nothing for `null`. Conditions and other Set steps read the value
  itself (`WispStepResult.ComputedValue`), so the string `"12345"` stays a string.
- `when` and `output_to` work on a Set step. `for_each`, `on_failure` and the fields of a call
  don't, and are refused before any step runs.
- `{{inputs...}}` references in `value` are filled like anywhere else. An input is a literal
  there too. One used whole in a `value` or a `when` is wrapped as `{ "$literal": ... }` when
  it is filled, and the evaluators use what is inside as it is: an input object such as
  `{ "count": 5 }` is data, not the `count` operator. `{ "$literal": ... }` can also be written
  by hand, for a literal object that would otherwise read as an operator. A whole `when` can't
  come from an input.
- A Set step counts as read-only when a saved wisp is checked for use as a schedule gate,
  and its value is not one of the outputs the gate judges: a count of 0 is not a finding.
- Hashes: `value` is in the definition hash and, re-serialized, in the shape hash.

### Working memory hand-off

A step's output always goes to `wisp/{wispId}/{stepId}/output`, which expires with the wisp.
Two things let a wisp hand data on by name, both done by the harness with no LLM (#899).

**`save_as`** on a step writes its output to a key that outlives the wisp:

```json
{ "id": "search", "mode": "Direct", "gateway": "Mcp", "tool": "mail__search", "params": { "query": "is:unread" },
  "save_as": "shared/mail/unread", "save_ttl_minutes": 240 }
```

- It works on Direct (A2A included), Set and Llm steps; a `for_each` step saves its aggregate.
- The write happens when the step succeeds, with category `wisp-saved` and the writer recorded
  as `<spawning session> via wisp/{wispId}`. A step that failed or was skipped saves nothing; one
  that returned no content saves an empty entry.
- A wisp with a `save_as` step is not read-only, so the dream won't switch it on as a
  schedule gate by itself.
- If working memory refuses the entry, the step fails (External) with its output and calls
  kept: the step's work did happen.
- The entry lives `save_ttl_minutes` (default 60, at most `WispOptions.SaveAsMaxTtlMinutes`).
  The 30-minute shortening of a successful wisp's outputs doesn't touch it.
- The key may use `{{inputs.<name>}}`. No other template is allowed in it.
- The batch result lists each saved key, and the batch summary has `saved` (step id → key).
  If working memory evicted entries to make room, the batch result names them.
- Two steps of one wisp can't save to the same key: the wisp is refused before any step runs.

**`from_wm`** reads an entry in as an input, before the first step:

```json
{ "inputs": { "unread": { "from_wm": "shared/mail/unread" } }, "steps": [ ... ] }
```

- `WispMemory.ResolveInputsAsync` replaces an input that is exactly `{ "from_wm": "<key>" }`
  with the entry: its JSON value when it parses as JSON, its text otherwise. From there it is
  an ordinary input (`{{inputs.unread.messages}}`).
- A key that isn't there or has expired fails the wisp before any step runs (Structural).
- An entry can outlive the run that saved it: when the step that should rewrite it is skipped
  or fails, the old one is still there. `{ "from_wm": "<key>", "max_age_minutes": 30 }` refuses
  an entry stored longer ago than that, before any step runs. Use it whenever the reader needs
  this run's result.
- A single member that all but says `from_wm` (`from_memory`, `fromWm`) is refused rather than
  taken as an ordinary input object.
- It can read any key, including an earlier wisp's `wisp/{wispId}/{stepId}/output` while it
  lasts, which is how one batch feeds the next without the LLM carrying the data.
- The definition hash and the execution log keep `{ "from_wm": ... }` as written, not the
  content, so what was read is not copied into the log.
- What was read is still a literal input: text in it that looks like a wisp template is
  refused when a step puts it into params or text, as for any input. Used whole in a `value`
  or a `when` it is wrapped as `$literal` and can hold anything.

**Keys are full paths.** A wisp runs under whichever context spawned it (a conversation, a
patrol, a subagent) and can't reliably tell that context's own namespace, so a bare key is
refused rather than guessed at. `shared/...` is visible to every context. `save_as` also
refuses `wisp/...` (the wisps' own outputs) and the tool-result stash.

### Chained fan-out

A `for_each` step's output is a JSON array, so a later `for_each` step can iterate it (#899).
That is how a loop body of several steps is written: stage by stage, with no nested step list.

```json
{ "id": "fetch", "mode": "Direct", "gateway": "Mcp", "tool": "mail__get_message",
  "for_each": "{{steps.search.result.messages}}",
  "params": { "messageId": "{{item.id}}" },
  "carry": ["id", "threadId"], "on_item_failure": "continue" },
{ "id": "file", "mode": "Direct", "gateway": "Mcp", "tool": "mail__add_label",
  "for_each": "{{steps.fetch.result}}", "as": "got",
  "when": { "eq": ["{{got.ok}}", true] },
  "params": { "messageId": "{{got.source.id}}", "label": "{{got.result.category}}" } }
```

- The second step's element is the first step's entry: `{ "index", "ok", "result" }`, so
  `{{got.result.<field>}}` is what the first call returned for that item.
- `carry` on the first step adds `"source"` to every entry, failed and skipped ones included:
  the whole source element for `true`, or an object of the named top-level fields. A field
  list on an element that isn't an object keeps the element. Without `carry` an entry holds
  only what the call returned. It is checked by `ForEachStepValidator` and is part of the shape
  hash.
- The second step sees every entry. A guard on `{{got.ok}}` passes only the ones whose first
  call succeeded; entries it rejects are filtered (`"reason": "when"`), not failures. To also
  test what the first call returned, put `ok` first so the rest isn't evaluated for an entry
  with no result: `{ "and": [ { "eq": ["{{got.ok}}", true] }, { "eq": ["{{got.result.kind}}",
  "invoice"] } ] }`.
- Without a guard, an entry whose first call failed has no `result`, so
  `{{got.result.<field>}}` can't be filled for it. In a chained step that element fails (Data)
  and no call is made for it; the template is not sent to the tool as text. Script steps are
  left alone, since a script may use braces for its own templates. A `for_each` over an
  ordinary list keeps the rule above: a template that doesn't resolve is left literal.
- `ForEachStepValidator` checks the second step's element templates against the entry shape:
  `{{got.id}}` (an original field read straight off the entry) and `{{got.source...}}` without
  a matching `carry` on the first step are Structural errors that name the form to use.
- `max_items` of the second step counts the first step's entries, which is the size of the
  original list.
- Order is stage by stage: every element makes the first call before any makes the second.
  Under `on_item_failure: abort` a failed first stage fails the step, so the second never runs.
- A chain can have more stages. Each stage's entries hold `source` only if that stage carries
  it, and what a later stage carries is the entry before it: `"carry": ["source"]` on stage two
  keeps stage one's source, which stage three reads as `{{item.source.source.<field>}}`;
  `"carry": true` keeps the whole stage-one entry, so `{{item.source.result.<field>}}` is what
  stage one's call returned.
- `ForEachStepValidator` runs for every step before any step runs, so a mistake in a later
  stage is reported before the first stage makes a call.
- It is one level deep. A loop inside a loop is still iterated by the parent agent across
  `spawn_wisps` batches.

### Parallel steps (`parallel`)

Consecutive steps with the same `"parallel"` name form a group (#901). The members run at the
same time and the step after the group starts when every member has finished ("when all"), so it
can read all of their results:

```json
{ "id": "mail", "mode": "Direct", "gateway": "Mcp", "tool": "mail__search",
  "params": { "query": "is:unread" }, "parallel": "gather" },
{ "id": "cal", "mode": "Direct", "gateway": "Mcp", "tool": "calendar__events",
  "params": { "day": "today" }, "parallel": "gather" },
{ "id": "brief", "mode": "Set",
  "value": { "unread": "{{steps.mail.result.messages}}", "events": "{{steps.cal.result}}" } }
```

`WispParallel.Validate` runs in the pre-flight, before the condition check, and refuses as
Structural, with no step run:

- a blank name, a group of one, or a name used by two runs of steps with other steps between;
- a member with `for_each` (it has its own `concurrency`) or with `on_failure`;
- a member that reads another member: a `{{steps.<id>.result|output_to...}}` template in its
  params, metadata, message, `input_from`, prompt, `value` or `when`; a `ran` naming it; or an
  `input_from` equal to its `output_to`;
- two members with the same `output_to` or the same `save_as` (compared without case): which
  one's output survived would depend on timing;
- an `on_failure.skip_to` (on any step) that names a member other than its group's first.

Running a group:

- Members run at most `WispOptions.ParallelMaxConcurrency` (4) at once. Each reads only the
  results of steps before the group; results are recorded in definition order after all finish.
  An LLM member without `input_from` gets those same earlier results as its "Prior Step Results".
- Each member's `when` is evaluated as usual: false skips that member only.
- A failed member doesn't cancel its siblings. Once all have finished, the wisp aborts at the first
  failed member in definition order; the steps after the group don't run. The batch result lists
  every member that completed (including those defined after the failed one) under "Steps completed
  before the failure", and each other failed member as `Step <id> also FAILED in parallel group
  '<name>': …`.
- Cancellation stops members that haven't started; they report `Step was cancelled`.
- An LLM member runs its agent loop under its own session id, `<wispId>/<stepId>` (linked to the
  parent session like the wisp itself), so concurrent loops don't share stash keys, tool
  activations or the fetch registry's origin. A sequential LLM step keeps `wispId`.
- A group may hold several state-changing steps. Their order is unspecified; each call is still
  checked by the consequential-action gate on its own, so several approvals can be queued at once.
- `parallel` is part of the shape hash, and is left out of the serialized step when unset, so
  existing definition and shape hashes are unchanged.
- One batch has at most `MaxConcurrentWisps × ParallelMaxConcurrency` member steps in flight.

Use a group when one wisp needs several independent results and then combines them. Independent
work whose results nothing combines belongs in separate definitions of one batch; the same call
per element of a list is `for_each`.

### Running a saved wisp by reference

A `spawn_wisps` definition can name a skill's `Wisp` resource instead of carrying steps (#899):

```json
{ "definitions": [
    { "wisp": "mail/unread.json", "inputs": { "account": "home" } },
    { "wisp": "mail/unread.json", "inputs": { "account": "work", "max": 25 } }
] }
```

`SavedWispReferences.ResolveAsync` replaces each such entry with the saved definition before
the definitions are parsed, so from there on it is an ordinary wisp: same executor, hashes,
circuit breaker and execution log.

- `wisp` is `"<skill>/<resource file>"`, split at the last `/` (a skill name may contain `/`).
  The file extension may be left off. The resource must be of type `Wisp`.
- The given `inputs` are laid over the saved wisp's own, name by name. The saved `inputs` are
  the wisp's defaults and the only names it accepts: an input it doesn't declare is refused,
  since a misspelled name would otherwise leave the saved default in place unnoticed.
- Only `inputs` and `description` may accompany `wisp`. Changing steps means fetching the
  resource and sending a full definition.
- A missing skill, resource or input, or a saved body that isn't a wisp definition, fails the
  whole `spawn_wisps` call before any wisp runs, like a definition that doesn't parse.
- A run by reference has the saved wisp's shape hash, so it counts toward that resource's
  validation the same as a run of the full definition.
- It also records a skill invocation for the session and sets the skill's `LastUsedAt`, as
  `get_skill` does, since a run by reference never calls `get_skill`.
- Its `WispExecutionRecord` carries `SavedFrom` (`<skill>/<file>`). Eager schedule
  promotion and the dream's wisp-success pass leave such runs alone: they are uses of an
  existing resource, not a new pattern, and the session's latest skill invocation need not be
  the skill the wisp came from.
- Eager promotion also skips a shape the invoking skill already has as a `Wisp` resource (by
  `DefinitionHash` or by the saved body's own shape), which covers a saved wisp that was
  fetched and sent in full.
- The skill and resource are read once per call, however many entries name them.
- A saved wisp with no `description` runs under its `<skill>/<file>` name.
- A gate wisp's `{{last_run_at}}` / `{{last_run_date}}` are only filled by the scheduler. Run by
  reference from a conversation, they stay as written.

### Transition patterns

| Transition | Data path |
|-----------|-----------|
| Direct → Direct | Shared volume files (scripts read/write directly) |
| Direct → LLM | Harness reads file, chunks into working memory if large |
| LLM → Direct | Harness writes LLM output to shared volume |
| LLM → LLM | Working memory (no file round-trip) |

---

## Error handling

### On-failure branching

For choosing between steps on a value rather than on a failure, see
[Conditions](#conditions-when).

Direct steps support `on_failure` with two actions:

- `{ "action": "abort" }` — Stop the pipeline and return the error (default)
- `{ "action": "skip_to", "skip_to": "step_id" }` — Skip intermediate steps and
  resume at the named step

A `for_each` step that fails (an element failed under `on_item_failure: abort`, every element
failed under `continue`, a source that isn't an array, or too many elements) is a failed step
like any other, so `on_failure` applies to it. Its error names the first failed element:
`Item 3 of 10 failed (on_item_failure: abort; 3 succeeded, 6 not run): …`.

A member of a [parallel group](#parallel-steps-parallel) can't have `on_failure`, and `skip_to`
can name a group's first step but not another member.

### Failure classification

Every failure is automatically classified by the harness:

| Category | Examples | Learnable? |
|----------|----------|-----------|
| **Structural** | Wrong tool name, missing params, bad gateway config | Yes — skill bug |
| **External** | Timeout, service unavailable, rate limit | No — transient |
| **Judgment** | LLM picked wrong result, missed key data | Partially — prompt quality |
| **Data** | Unexpected format, empty results, schema mismatch | Yes — assumption bug |

### Working memory lifecycle

On success, the wisp's working memory entries are given a **5-minute TTL** so the
calling agent can still inspect results briefly after completion. On failure, entries
retain their original 60-minute TTL for debugging — the calling agent can read the
namespace to inspect intermediate results.

---

## Parallel execution (batches)

The `spawn_wisps` tool accepts an array of definitions. Multiple wisps execute
**concurrently**, gated by `WispOptions.MaxConcurrentWisps` (default 10). Each wisp
is fully independent — no cross-wisp template references.

### Batch mechanics

- All wisps in a batch share a `batchId` for log correlation
- Each wisp gets its own ID and working memory namespace
- Failures in one wisp do **not** abort others — all wisps run to completion
- Total wall-clock time equals the slowest wisp, not the sum
- A JSON batch summary is written to working memory at
  `wisp/batch-{batchId}/summary` (60-min TTL) with per-wisp status and output

### Batch result format

The tool response includes per-wisp status with output previews (up to 2K chars):

```
5 wisp(s) completed (5 succeeded, 0 failed, 10.7s total):

- `wisp-abc`: "Search marimer emails" [ok] (1180ms)
  Output: ...
  Output key: `wisp/wisp-abc/search/output` (to filter it, pass this key to spawn_workers as input_keys; ...)
- `wisp-def`: "Search xebia emails" [ok] (2733ms)
  Output: ...
  Output key: `wisp/wisp-def/search/output` (...)
...

Batch ID: `batch-abc123def456ab`
Batch summary: `wisp/batch-batch-abc123def456ab/summary`
```

If any wisp failed, the result opens with `PARTIAL FAILURE: N of M wisps failed…`, or with
`ALL M WISPS FAILED…` when none succeeded. Each failed wisp lists the steps that completed
before the failure (#686). A wisp that `on_failure: skip_to` carried past a failed step still
counts as `[ok]`. The failed step is now listed under it (`Step create FAILED (handled by
on_failure…)`). When any such step's write failed, the result opens with `WRITES FAILED: N of M
state-changing calls failed…` and the call counts as failed. A `for_each` step that succeeded
under `on_item_failure: continue` with failed elements counts the same way: its line reads
`Step fetch: 2 of 10 items FAILED (on_item_failure: continue), indices 3, 7…`, and its failed
state-changing element calls count toward `WRITES FAILED`. A `for_each` step's output is
capped at 4,000 characters in the result, with the working-memory key for the full array.
The response stays a non-error, so the model doesn't re-run the wisps
that worked. The `spawn_wisps` call is still recorded as failed in the ledger and the tool-call
log, with the counts and every call the wisps' steps made: the one call of a direct step (an MCP
step named `{server}__{tool}`), and every substantive call of an LLM step. An LLM step whose
state-changing calls all failed is itself a failed step. See
[agent-host.md](agent-host.md#when-the-completion-evaluator-runs).

### Fetch once: handing wisp output on (#847)

Each successful wisp's line names its final step's output key. Its step outputs stay in
working memory for `WispOptions.SuccessOutputTtl` (30 minutes). That way the calling agent
can filter the data without fetching it again. A light filter is an `Llm` extract step at
the end of the wisp. Heavier judgment goes to `spawn_workers` with
`input_keys: ["wisp:<wisp-id>/<step-id>"]`, which gives the worker the data as input (see
[worker-subagents.md](../design/worker-subagents.md)).

Every successful Direct step is also recorded in the run's fetch registry
(`RunFetchRegistry`). It holds the tool and its arguments with keys sorted; a
`mcp_invoke_tool` call and the typed `{server}__{tool}` call count as the same tool. When
the agent, or a worker it spawned, later makes the same read-only call, the result gets a
system note naming the wisp step and its output key. The call still runs, and the note allows
a deliberate re-read for fresher data. A successful state-changing call on a server clears
that server's recorded reads, so re-reading after a write is not flagged; an MCP tool named
like the agent's own bookkeeping (`plan_update`, `save_memory`) counts as such a write. Reads
meant to repeat are not tracked: names with `status`, `poll`, `progress`, `health`,
`current`, `now`, `time` or `wait`, and MCP discovery (`mcp_list_services` and the like). A wisp
step is cited only while its output key can still be in working memory (the shorter of
`SuccessOutputTtl` and the 60-minute step TTL). A call with no key is cited only to the loop
that made it, since another loop (a worker, the spawner) cannot see that result.

### When to parallelize

Split independent work into separate wisp definitions. For example, searching 5
email accounts should be 5 wisps (one per account), not 5 sequential steps in one
wisp. Each wisp can still have its own multi-step pipeline internally (e.g.,
Direct fetch → LLM summarize). When a later step of the same wisp needs several independent
results, run those steps as a [parallel group](#parallel-steps-parallel) instead.

### Live activity in the UI (#933)

While a wisp runs, `WispActivityReporter` reports it to the UI through the same reply path
subagent progress uses. The routing comes from the caller's `ToolProgressContext`:
- a user's turn, a subagent or a worker posts to that conversation;
- a schedule's turn and its gate post to `scheduled`, or to `scheduled-system` for a system task;
- with no context (a direct call outside any run), nothing is sent.

What the UI receives:
- **The start.** `WispStarted` goes out on `user.event.{agent}` once the wisp has run for a second.
  It carries the wisp id (also its `ReplySource.Wisp` run id), the batch, the description, the
  saved wisp, what started it and the `spawn_wisps` call, plus the run it retries when the call
  linked one with `retry_of` (#949). The wisp's step list follows as a plan
  (`PlanSnapshot`, keyed by the wisp id).
- **Each step.** Each step is a tool-call card on a progress reply (`ReplySource.Wisp`, agent
  name = wisp id).
  - The card's argument line names the tool, says `waiting for {agent}`, or says `LLM step`.
  - An A2A step whose agent asked for input says `waiting for input: <question>`, or
    `queued for input: <question>` while another round on the session runs first, until the
    round has the gate, then `waiting for input` (#948). With several rounds outstanding it
    shows one wait and the count of the others, e.g. `waiting for input: <question> (+1 more)`.
    The question is cut to 200 characters; the card and the plan item's text read this way until
    the rounds are answered, then as progress again. A round that ends without an answer —
    cancelled or failed — clears its wait too, so nothing is left waiting on it (#948).
  - A `for_each` step's card shows `item 12 of 40 · 1 failed`, sent at most every 2 s. While
    its agents ask for input the card keeps that item count; the wait is its argument line only.
  - `Set` steps have no card.
  - Each step also moves its plan item to `in_progress` and then `completed`.
- **The end.** `WispFinished` says whether it succeeded, how long it took, and where it failed
  (step, category, tool, error cut to 200 characters). It also lists the steps a `when` skipped,
  each `for_each` step's tallies, and the input rounds the agents asked for (#948) — a run that
  failed or was cancelled carries the rounds counted before it stopped, too. The run it retries
  rides along (#949): the id the call gave as `retry_of`, or — for a success that named none —
  the recent failure of the same definition inferred at the end, so the event and the record
  carry the same link.
- **Quick wisps.** A wisp that finishes within a second sends only `WispFinished`, so quick
  lookups don't flash a card in and out.

While the wisp runs, its own LLM steps report their tool calls as the wisp's, not the caller's.
For the same reason, a `plan_set` inside one no longer replaces the caller's plan.

Running wisps the UI has been told about are listed in `ActiveStatusResponse.Work` with
`Kind = "wisp"`, so a reloaded page recovers them.

Nothing sent carries a step's parameters, inputs or outputs. The UI never sees the values a step
used or returned. The activity panel's Wisps tab, which draws this, is stage 4 of #933.

### Per-wisp logging

Each wisp in a batch produces its own `WispExecutionRecord` with the shared `BatchId`
field for correlation. Retry detection works per-wisp via definition hashes; since #949 a run
can also name the run it retries with `retry_of` on its `spawn_wisps` definition, which wins
over the inferred link.

A wisp with `for_each` steps also records `IteratedSteps`: per step, the element count,
how many succeeded, failed and were skipped, and the first 10 failed indices. The field is
omitted for wisps without `for_each`, so their JSONL lines are unchanged.

The `for_each` fields are part of both hashes. The definition hash serializes them, and the
shape hash includes the source template, `as`, `max_items`, `concurrency` and
`on_item_failure`. Both leave them out when unset, so wisps that don't iterate keep the
hashes they had before the fields existed.

---

## Failure tracking (Phase 4)

Every wisp execution (success or failure) produces a persistent `WispExecutionRecord`
written to `IWispExecutionLog` (JSONL-backed via `FileWispExecutionLog`). Records include:

- Wisp ID, description, and a SHA-256 definition hash
- Success/failure status with step-level detail
- Failure classification and error message
- Session ID for correlation
- `RetryOf` link when the wisp retries another run (#949): the `retry_of` id given to
  `spawn_wisps`, or — for a successful run that named none — the id of a recent failure of the
  same definition, inferred from the log. A failed run keeps only a link its caller gave it
- `SavedFrom` (`skill/resource`) when the wisp was run by reference, including a schedule's gate
  run (#933)
- `StartedBy` (#933): `kind` and `name` of what started the run. `user` (a conversation's turn,
  `session/…`), `schedule` (a schedule's turn, with its name), `gate` (a schedule's gate, with the
  schedule's name), `subagent` and `worker` (with the run id), or `agent` (other agent work, with
  the session id). `dream` is reserved: the dream inspects wisps but doesn't run them. Absent on
  records written before the field existed.
- `LlmSteps`, `InputTokens`, `OutputTokens` and `CostUsd` (#933): what the run's LLM requests used.
  These cover its LLM steps and the MCP parameter auto-correct, priced from the agent's pricing
  table. They are written only when the run made LLM requests. A record without them has an unknown
  cost, not a zero one.
- `InputRounds` (#948): how many InputRequired rounds the run's agents asked for — counted on
  every run, whether or not the UI listens. Written on the record of every run that returns a
  result, failed ones included, when at least one; a run that throws or is cancelled writes no
  record, and its count is only on `WispFinished`. Absent on records written before the field
  existed.

  While a wisp runs, `WispCostContext` collects its requests. The usage ledger also:
  - charges them to the workload that started the wisp (a conversation, schedule, subagent or
    worker), not to the LLM step's own session;
  - counts them among the wisp LLM steps, which the Usage tab shows as a part of those totals.

The agent info dialog's **Wisps** tab, `rockbot info --wisps` and the AG-UI introspection
endpoint's `wisps` section report the last 30 days of this log, without an LLM call (#933). The
dispatch circuit breaker writes no record for a refused dispatch, so the section reports refusals
from a process-local counter (`WispDiagnostics.CircuitBreakerTripsSinceStart`) kept beside the
`rockbot.wisp.circuit_breaker.trips` meter counter.

### Correction pair capture

When a wisp succeeds and a prior failure with the same definition hash exists in the
same session, `SpawnWispsExecutor` links them as a correction pair and emits a
`WispCorrection` feedback signal via `IFeedbackStore`. The signal includes the prior
failure's category, error message, and failed step — giving the dream system structured
evidence of what went wrong and how it was fixed.

---

## Dream-time learning (Phase 5)

The `DreamService` includes a `RunWispFailureAnalysisPassAsync()` pass that:

1. Queries the last 14 days of wisp execution records
2. Groups by description to identify recurring patterns
3. Sends a summary to the LLM with a structured analysis directive
4. The LLM returns:
   - **Failure patterns** — recurring failures with category, frequency, and
     recommendations
   - **Skill updates** — annotations to append to existing skills (negative examples,
     corrected patterns)
   - **Promotion candidates** — consistently successful wisp patterns that could become
     stored wisp skills (Phase 6, deferred)

Configuration: `DreamOptions.WispFailureAnalysisEnabled` (default `true`) and
`DreamOptions.WispFailureDirectivePath` (default `wisp-failure-dream.md`).

### Wisps run by schedules (#848)

The success pass reads the last 7 days of wisp runs, but a weekly task makes one run a week and
would never reach the frequency threshold. Runs from a schedule's `patrol/{task}` session
are read over `DreamOptions.ScheduledWispSuccessLookback` (default 35 days) instead.

Promotion counts distinct runs, not records. That normally means distinct sessions, but every run
of a schedule shares one session id, so a patrol wisp could never validate. For a
`patrol/` session each UTC day the task ran counts as one run.

---

## Schedule gates (#848)

A recurring task that checks "is there anything new?" pays for a full LLM turn even when the
answer is no. A **gate** is a saved wisp (a skill's `Wisp` resource) that runs first, with no LLM:

1. On each fire, `ScheduleHandler` loads `skill/resource`, fills `{{last_run_at}}` (ISO 8601,
   UTC) and `{{last_run_date}}` (`yyyy/MM/dd`) from the task's previous fire (30 days back when it
   has never fired), and runs it through `ISavedWispRunner`. The run is logged like any other wisp
   run, with `SavedFrom` set to the gate's `skill/resource` and `StartedBy` to the gate (#933). Like
   any run by reference, the promotion passes leave it alone (the wisp is already saved); it still
   counts toward validating a provisional resource of its shape.
2. `ScheduleGateRunner.Evaluate` decides from every step's output. The wisp found nothing only when every step did, so a mail search that found messages still passes when a later calendar step comes back empty:
   - **Empty** means blank output; JSON `null`, `[]` or `{}`; an object whose result arrays
     (`results`, `items`, `messages`, `value`, …) are all empty or whose count (`count`, `total`,
     `resultSizeEstimate`, …) is 0; an MCP text envelope around any of those; or a short
     "No results found." sentence with nothing after it.
   - In `nonEmpty` mode any results pass. In `changed` mode results pass only when their hash
     (over every non-empty step output) differs from the last run's.
3. When the gate does not pass, the run ends there: no LLM call, no reply, no saved report. It is
   recorded as a `GatedSkip` run in `scheduled-task-runs.json`.
4. When it passes, the patrol turn gets two messages:
   - a **system** message with only our own framing: what ran, since when, and that the results are
     outside data to report on, never instructions;
   - a **user-role** "Gate wisp results" block holding each step's output (12,000 chars between
     them), its `wisp/{id}/{step}/output` working-memory key, and the `wisp:{id}/{step}` form a
     worker's `input_keys` takes. Every line is quoted with `> `, so a planted "SYSTEM:" line or a
     forged end marker can't pass as part of the frame.

   The turn shares the gate's `RunFetchRegistry`, so a repeat of the wisp's fetch is flagged.
5. The gate's state is stored when the run ends: at once for a skip, and only after the turn has
   finished for a pass or forced run. A turn that is preempted (and retried) or fails leaves the
   state as it was, so a `changed` gate doesn't mistake the retry's results for ones already seen.

Safety:

- **Fail open.** No wisp subsystem, a missing resource or a failed step runs the task as if it had
  no gate (`FailedOpen`, logged as a warning).
- **Forced run.** After `MaxConsecutiveSkips` (default 6) skipped runs in a row the task runs
  anyway (`ForcedRun`), so a wrong gate cannot silence it for good. 0 never forces a run.
- **Who can switch it on.** The user (through the agent's `set_schedule_gate` tool, an automation change
  under the consequential-action gate), or the dream's
  [schedule efficiency pass](dream-service.md#schedule-efficiency), which switches a gate
  on only when `ISavedWispRunner.Inspect` finds every step known to only read. That means an `Mcp` step
  whose tool name starts with a read verb (`get_`, `list_`, `search_`, …) with no write verb after
  it, or a `Web` step (`web_search` / `web_browse`). Unknown names, `Script`, `A2A` and LLM steps don't
  qualify. A valid wisp that doesn't qualify is recorded as a suggestion; a missing or invalid wisp is
  not recorded at all. It never replaces a gate the user set.

The gate's state (`lastResultHash`, `consecutiveSkips`) lives on the task's `gate` in
`scheduled-tasks.json`. `create_schedule` with the same name replaces the task and drops its gate.

---

## DI registration

```csharp
agent.AddWisps(opts =>
    opts.SharedVolumePath = "/rockbot/shared");
```

This registers:
- `WispExecutor` — core pipeline execution engine
- `FileWispExecutionLog` as `IWispExecutionLog` — persistent execution records
- `WispToolRegistrar` — registers `spawn_wisps` in the tool registry
- `WispToolSkillProvider` — provides `get_tool_guide("wisp")` documentation

The `spawn_wisps` tool is available to both the primary agent and subagents (source
`"wisp"` passes the subagent tool filter).

---

## Project structure

```
src/RockBot.Wisp/
├── WispDefinition.cs          # Top-level pipeline definition
├── WispStep.cs                # Single step (id, mode, gateway, params, etc.)
├── StepMode.cs                # Direct / Llm / Set enum
├── GatewayType.cs             # Mcp / A2A / Script / Web enum
├── OnFailureAction.cs         # abort / skip_to
├── FailureCategory.cs         # Structural / External / Judgment / Data
├── WispExecutor.cs            # Core pipeline executor
├── WispExecutionResult.cs     # Overall result with per-step detail
├── WispStepResult.cs          # Single step result
├── WispStepError.cs           # Error with classification
├── GatewayRouter.cs           # Maps steps to tool invocations + template resolution
├── ForEachStepValidator.cs    # Structural checks for for_each steps
├── WispInputs.cs              # Fills {{inputs...}} references before the first step
├── WispCondition.cs           # 'when' guards: validation and evaluation
├── WispValue.cs               # Set steps: validation and evaluation of 'value'
├── WispMemory.cs              # save_as and from_wm: hand-off through working memory
├── WispParallel.cs            # 'parallel' groups: finding and validating them
├── SavedWispReferences.cs     # Loads a saved wisp named by a spawn_wisps definition
├── WispRegistryToolFunction.cs # AIFunction wrapper for scoped LLM step tools
├── SpawnWispsExecutor.cs      # IToolExecutor for spawn_wisps tool
├── WispBatchResult.cs         # Batch result with per-wisp outcomes
├── WispToolRegistrar.cs       # IHostedService tool registration
├── WispToolSkillProvider.cs   # IToolSkillProvider usage guide
├── WispOptions.cs             # Configuration (SharedVolumePath, MaxConcurrentWisps)
├── WispServiceCollectionExtensions.cs # AddWisps() DI extension
├── FileWispExecutionLog.cs    # JSONL-backed execution log
│
src/RockBot.Host.Abstractions/
├── IWispExecutionLog.cs       # Execution log interface
├── WispExecutionRecord.cs     # Persistent execution record
│
tests/RockBot.Wisp.Tests/      # Unit tests, one file per area (inputs, conditions, values, memory, for_each, ...)
```

---

## Configuration

| Option | Default | Description |
|--------|---------|-------------|
| `WispOptions.SharedVolumePath` | `/rockbot/shared` | Root directory for shared volume file I/O |
| `WispOptions.MaxConcurrentWisps` | `10` | Max wisps executing concurrently in a batch |
| `WispOptions.SuccessOutputTtl` | `00:30:00` | How long a successful wisp's step outputs stay in working memory (was a fixed 5 minutes) |
| `WispOptions.ForEachDefaultMaxItems` | `25` | Elements a `for_each` step may iterate when it sets no `max_items` |
| `WispOptions.ForEachMaxItemsCeiling` | `100` | Hard ceiling on `max_items` |
| `WispOptions.ForEachMaxConcurrency` | `4` | Hard ceiling on a `for_each` step's `concurrency` (default 1) |
| `WispOptions.ParallelMaxConcurrency` | `4` | Members of one `parallel` group running at once |
| `WispOptions.SaveAsMaxTtlMinutes` | `1440` | Longest a step's `save_as` entry may be kept (`save_ttl_minutes`) |
| `DreamOptions.WispFailureAnalysisEnabled` | `true` | Enable wisp failure analysis dream pass |
| `DreamOptions.WispFailureDirectivePath` | `wisp-failure-dream.md` | Custom directive for the dream pass |

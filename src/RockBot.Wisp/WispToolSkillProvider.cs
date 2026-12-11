using RockBot.Tools;

namespace RockBot.Wisp;

/// <summary>
/// Provides a skill guide for the wisp executor subsystem.
/// </summary>
public sealed class WispToolSkillProvider : IToolSkillProvider
{
    public string Name => "wisp";
    public string Summary => "Lightweight pipelines for multi-step tasks whose calls you know up front (spawn_wisps): fixed sequences, a call per list item (for_each), conditions, parallel steps, inputs. Saved wisps run by reference. Much cheaper than workers or subagents; use first.";

    public string GetDocument() =>
        """
        # Wisp Pipeline Guide

        A wisp is a **deterministic pipeline** — a static step graph the harness executes
        top-down. It has exactly one loop: a Direct step can run once per element of a list
        an earlier step returned (`for_each`, below). A step can carry a condition that skips
        it (`when`, below), which is how if/else and switch are written. Consecutive
        independent steps can run at the same time (`parallel`, below). No other loops, no
        steps decided at run time, no cross-wisp state. Iteration that needs more than that —
        nested discovery, judgment between stages — happens in the *parent agent*, by
        calling `spawn_wisps` more than once.

        Unlike subagents (which receive full agent context on every LLM round-trip),
        wisps execute steps with minimal or zero LLM involvement — saving 80-95% of tokens
        for structured workflows.

        **Shape check before authoring:**

        | Good wisp | Bad wisp |
        |-----------|----------|
        | `fetch_event → transform → write_file → send_email` | `discover_accounts → for-each-account: discover_calendars → for-each-calendar: fetch_events` |
        | `search_mail → for_each message: get_message` | Step count depends on runtime data |
        | Every step's inputs are known (or come from a prior step) | A loop nested inside another loop |
        | Fan-out is one Direct call per element of one list, or a chain of them | A loop whose body needs judgment between its steps |
        | Independent fetches side by side (`parallel`), then a step that uses both | A parallel step that needs its sibling's result |

        If the shape on the right is what you need, the iteration lives in the parent agent
        (see "When a single wisp is not enough" below).

        ## When to use wisps vs. subagents

        | Use a **wisp** when... | Use a **subagent** when... |
        |------------------------|---------------------------|
        | Steps are known in advance | Task requires discovery/improvisation |
        | Mostly tool calls with known parameters | Heavy judgment or multi-turn reasoning |
        | Data pipeline: fetch → transform → output | Open-ended research or analysis |
        | 2-12K tokens total | 60-80K tokens acceptable |

        **Wisps are a bad fit when:**

        - The number of steps isn't known until something earlier runs.
        - A loop other than `for_each` is required (while-condition, retry-until, a loop
          nested inside another loop).
        - Results of one step determine how many *different* downstream steps there should be.
        - Branching that changes the plan is needed. A `when` guard can skip a step or pick
          between known steps; it can't decide what the steps are.
        - Heavy reasoning or multi-turn deliberation is required inside the pipeline.

        In those cases, either the **parent agent** does the iteration (spawning additional
        wisp batches — see next section), or the whole task belongs in a **subagent** that
        can itself spawn wisps for the procedural sub-steps.

        ## When a single wisp is not enough

        A wisp has a static step graph — it cannot generate new steps from runtime data. It
        can run one Direct step once per element of a discovered list (`for_each`, next
        section), and chain a second such step over the first one's result. When the per-item
        work needs judgment between calls, or the fan-out is nested, iterate at the agent level
        by calling `spawn_wisps` more than once.

        **Batch or `for_each`?** Independent work you already know goes in a **batch**: one
        definition per item in a single `spawn_wisps` call. Fan-out over a list a step
        discovers at runtime uses **`for_each`** inside one wisp.

        **Static fan-out** — you know the N items up front (e.g. a known list of accounts
        to query). Put N definitions in a single `spawn_wisps` call; each has a literal
        per-item `params`:

        ```json
        {
          "definitions": [
            { "description": "Events for marimer-work",
              "steps": [{ "id": "e", "mode": "Direct", "gateway": "Mcp",
                          "tool": "calendar-mcp__get_calendar_events",
                          "params": { "accountId": "marimer-work", "timeZone": "America/Chicago",
                                      "startDate": "2026-04-23", "endDate": "2026-04-23" }}]
            },
            { "description": "Events for xebia",
              "steps": [{ "id": "e", "mode": "Direct", "gateway": "Mcp",
                          "tool": "calendar-mcp__get_calendar_events",
                          "params": { "accountId": "xebia", "timeZone": "America/Chicago",
                                      "startDate": "2026-04-23", "endDate": "2026-04-23" }}]
            }
          ]
        }
        ```

        **Dynamic fan-out, one level** — you discover the N items at runtime and each needs
        one call: use `for_each` (next section). `list_accounts → for_each account:
        get_calendar_events` is one wisp, zero LLM tokens.

        **Dynamic fan-out, more than one level, or more than one call per item** — iterate
        in the parent agent:

        1. Discover. Either a direct call to the typed tool (`calendar-mcp__list_accounts`) or a
           small discovery wisp that returns the list.
        2. Read the result in the parent agent.
        3. Compose a second `spawn_wisps` call with N definitions, one per discovered
           item. Each has literal `params`, and each can be a multi-step pipeline.

        **Multi-stage fan-out — a worked example.** Suppose the user asks "show me every
        meeting tomorrow across all my accounts." The enumeration shape is
        `accounts → calendars per account → events per calendar`. Each stage's count
        depends on the previous stage's data, so no single wisp can express it. The
        parent agent runs it as a sequence of batches:

        1. **Batch 1 — discover accounts.** One wisp (or a direct call to the typed tool):
           `list_accounts` → returns `["marimer-work", "xebia", "personal"]`.
        2. **Read** the result in the parent agent.
        3. **Batch 2 — parallel per account.** One `spawn_wisps` call with N=3 definitions,
           each calling `list_calendars` with a literal `accountId`. They run concurrently.
           (Steps 1-3 alone could be one wisp with `for_each`; it is the second level of
           fan-out, over every account's calendars, that needs the parent.)
        4. **Read** the batch summary; collect the (accountId, calendarId) pairs.
        5. **Batch 3 — parallel per calendar.** One `spawn_wisps` call with one definition
           per (accountId, calendarId) pair, each calling `get_calendar_events` with literal
           params. Again concurrent.
        6. **Aggregate** the results in the parent agent and answer the user.

        Every wisp in every batch is static and deterministic. The dynamism lives in the
        agent's decision to build the next batch from the previous batch's output. This
        is much cheaper than a subagent — each per-item wisp costs zero LLM tokens — but
        it does require the parent agent to hold state between batches.

        ## for_each — fan a Direct step out over a list

        A Direct step with `for_each` runs once per element of a JSON array an earlier step
        returned. The harness does the iterating: **zero LLM tokens**, however many items.

        ```json
        {
          "description": "Fetch every unread message from Contoso",
          "steps": [
            {
              "id": "search",
              "mode": "Direct",
              "gateway": "Mcp",
              "tool": "mail__search_messages",
              "params": { "accountId": "work", "query": "from:contoso is:unread" }
            },
            {
              "id": "fetch",
              "mode": "Direct",
              "gateway": "Mcp",
              "tool": "mail__get_message",
              "for_each": "{{steps.search.result.messages}}",
              "as": "msg",
              "params": { "accountId": "work", "messageId": "{{msg.id}}" },
              "max_items": 25,
              "concurrency": 4,
              "on_item_failure": "continue"
            }
          ]
        }
        ```

        - **`for_each`** — exactly one `{{steps.<id>.result}}` or `{{steps.<id>.result.<path>}}`
          template naming an **earlier** step. It must resolve to a JSON array (the output
          itself, or the field at the path). Anything else fails the step (Data) with a
          message naming what it found — point the path at the array field.
        - **Item templates** — in `params`: `{{item}}` is the current
          element, `{{item.a.b}}` a field inside it, `{{item_index}}` its zero-based position.
          `"as": "msg"` adds `{{msg}}` / `{{msg.id}}` as an alias. Values are inserted like
          step templates: strings unwrapped, objects/arrays as JSON. `{{steps.<id>.result...}}`
          templates still work alongside them.
        - **`max_items`** — default 25, ceiling 100. A longer list **fails the step before any
          item runs**; nothing is silently dropped. Raise `max_items` or narrow the source
          (smaller page size, stricter query).
        - **`concurrency`** — items in flight at once; default 1, maximum 4.
        - **`on_item_failure`** — `abort` (default): the first failure stops launching new
          items and fails the step (use `on_failure` to skip past it). `continue`: the rest
          still run, and the step succeeds if at least one item did; the batch result then
          says how many items FAILED and which.
        - An **empty list** succeeds with `[]` and makes no calls.

        **Result.** The step's output is a JSON array in input order, whatever order the
        items finished in:

        ```json
        [
          { "index": 0, "ok": true, "result": { "id": "m1", "subject": "..." } },
          { "index": 1, "ok": false, "error": "Message not found", "category": "Data" },
          { "index": 2, "ok": false, "skipped": true }
        ]
        ```

        `result` is the call's output as its JSON value when it is JSON (objects, arrays,
        numbers, booleans), otherwise a string. `skipped` marks items that never ran because
        an earlier one failed under `abort`. Later steps use `{{steps.fetch.result}}` as
        usual, and an `Llm` step gets it in its prior-step input. The array is kept in working
        memory at `wisp/{wispId}/{stepId}/output` even when the step fails, so you can see
        which items did their work. The batch result shows at most ~4,000 characters of it.

        **Limits.** `for_each` works on Direct steps only (Mcp, A2A, Script, Web). An `Llm` step
        cannot iterate — make the per-item call a Direct step, or give one `Llm` step the
        whole list. An A2A step that iterates makes one agent call per element, each waiting
        for its own answer; put `{{item}}` in its `message` or `metadata`. With the default
        `concurrency` of 1 the agent gets one call at a time; raise it only when the agent can
        take several at once. `{{item}}` in a step without `for_each` is an error, not a literal.
        One `for_each` step is one tool call per item. For more calls per item, chain a
        second `for_each` over the first one's result (below). A loop inside a loop belongs in
        the parent agent (see above).

        **Several calls per item (chained `for_each`).** A `for_each` step's result is a
        list, so another `for_each` can run over it. That gives a loop body of several steps,
        run stage by stage: every item does step one, then every item that got through does
        step two.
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

        - Each entry of the first step is `{ "index", "ok", "result" }`. In the second step
          `{{got.result...}}` is what the first call returned for that item.
        - **`carry`** keeps the original element in the entry as `"source"`: `true` for the
          whole element, or a list of its fields. Without it the second step can only see
          what the first call returned.
        - **Guard on `ok`.** The second step sees failed and skipped entries too;
          `"when": { "eq": ["{{got.ok}}", true] }` passes only the ones that worked. To also
          test the result, put `ok` first:
          `{ "and": [ { "eq": ["{{got.ok}}", true] }, { "eq": ["{{got.result.kind}}", "invoice"] } ] }`.
          Without a guard, an entry with no result fails as an element; no call is made.
        - For a third stage, stage two must carry too: `"carry": ["source"]` on stage two
          keeps the original element, read in stage three as `{{item.source.source.<field>}}`.
        - This is stage by stage, not item by item, and still one level deep: a loop inside
          a loop (for each account, for each calendar) belongs in the parent agent.


        ## spawn_wisps

        Execute one or more wisp pipelines. Multiple wisps run **concurrently** (up to the
        configured limit). Returns a batch result with per-wisp success/failure and writes
        a JSON summary to working memory for programmatic consumption.

        ### Definition format

        ```json
        {
          "definitions": [
            {
              "description": "Human-readable description of what this pipeline does",
              "tools": ["web_browse"],
              "steps": [
                { "id": "step1", "mode": "Direct", "gateway": "...", ... },
                { "id": "step2", "mode": "Llm", "prompt": "...", ... }
              ]
            }
          ]
        }
        ```

        A single wisp works fine — just pass a one-element array.

        ### Parallel execution

        When multiple definitions are provided, wisps execute concurrently:
        - Each wisp is fully independent — no cross-wisp template references
        - Failures in one wisp do NOT abort others
        - All wisps complete before results are returned
        - Concurrency is gated by the system (callers don't need to worry about limits)
        - To run steps of one wisp at the same time and combine their results, use a
          `parallel` group (see Data flow between steps)

        ### Batch result format

        ```
        3 wisp(s) completed (2 succeeded, 1 failed, 1.2s total):

        - `wisp-abc123`: "Fetch calendar events" [ok] (800ms)
          Output: ...
          Output key: `wisp/wisp-abc123/list/output` (...)
        - `wisp-def456`: "Search recent emails" [ok] (1.2s)
          Output: ...
          Output key: `wisp/wisp-def456/search/output` (...)
        - `wisp-ghi789`: "Check project status" [failed] (600ms)
          Error (External): Service unavailable

        Batch ID: `batch-abc123def456ab`
        Batch summary: `wisp/batch-batch-abc123def456ab/summary`
        ```

        The batch summary is always written to working memory as JSON, enabling
        downstream steps to programmatically inspect results.

        ### Using a wisp's output — fetch each thing once

        A wisp's data is already fetched. **After a wisp succeeds, do not call the same
        tool with the same arguments yourself, and do not brief a worker to re-run it.**
        A call that repeats an earlier fetch in the same run gets a system note saying
        where the data already is. Pick how to use the output by how much filtering it needs:

        - **Small enough to read:** use the inlined `Output` directly.
        - **Too big or noisy, light filter:** end the wisp with an `Llm` extract step
          (`input_from` the fetched data, a short prompt such as "keep only messages
          from X; return id, subject, date as JSON"). It runs on the cheap wisp model,
          and the wisp returns the small result instead of the raw dump.
        - **Heavier judgment:** pass the `Output key` to `spawn_workers` as
          `input_keys: ["wisp:<wisp-id>/<step-id>"]`. The worker filters the data it is
          given instead of fetching it again.

        A successful wisp's outputs stay in working memory for 30 minutes (configurable).

        ### Step modes

        - **`Direct`** — The harness calls the tool with exact parameters you provide.
          **Zero LLM tokens.** Use for all deterministic operations.
        - **`Llm`** — A lightweight LLM interprets your prompt and makes tool calls.
          **The wisp LLM has NO agent context** — no soul, no memory, no conversation
          history, no skill index, no directives. It receives only the wisp step prompt
          and any data injected via `input_from`. Your prompt must be completely
          self-contained: include all relevant context (names, dates, timezone, format
          requirements) directly in the prompt text. Use only when judgment is needed
          (selection, filtering, summarization).

        ### Gateways (for Direct steps)

        Each Direct step routes through a gateway that maps to the correct registered tool.

        **IMPORTANT:** Tool arguments go in the `"params"` field (not `"input"` or
        `"arguments"`). Include ALL required parameters — the harness passes them
        directly to the tool with no defaulting or inference. For MCP tools that take
        no arguments, you may omit `params` entirely (or set it to `{}`).

        **MCP** — Call any MCP server tool. Name it by its typed name, exactly as it
        appears in your tool list (`server__tool`); `params` are that tool's own arguments,
        with the schema you see for it:
        ```json
        {
          "id": "get_emails",
          "mode": "Direct",
          "gateway": "Mcp",
          "tool": "ms365__search_emails",
          "params": { "query": "from:sales subject:report", "max_results": 5 },
          "output_to": "wisp-data/emails.json"
        }
        ```

        For a no-argument MCP tool, `params` can be omitted:
        ```json
        {
          "id": "list_calendars",
          "mode": "Direct",
          "gateway": "Mcp",
          "tool": "ms365__list_calendars"
        }
        ```

        A tool that has no typed name (rare — e.g. a name too long for one) is called with
        `server` plus the server's own tool name instead: `"server": "ms365", "tool": "list_calendars"`.
        That form works for every tool.

        **Script** — Execute a Python script in an ephemeral container:
        ```json
        {
          "id": "parse",
          "mode": "Direct",
          "gateway": "Script",
          "params": {
            "script": "import json\nwith open('/rockbot/shared/wisp-data/emails.json') as f:\n    data = json.load(f)\nprint(json.dumps(data))",
            "pip_packages": ["pandas"],
            "timeout_seconds": 60
          }
        }
        ```

        **Web** — Web search or page browsing:
        ```json
        {
          "id": "search",
          "mode": "Direct",
          "gateway": "Web",
          "tool": "web_search",
          "params": { "query": "quarterly earnings report", "count": 5 }
        }
        ```

        **A2A** — Invoke an external agent:
        ```json
        {
          "id": "analyze",
          "mode": "Direct",
          "gateway": "A2A",
          "agent": "market-analyst",
          "skill": "competitive-analysis",
          "message": "Analyze the data at /rockbot/shared/wisp-data/merged.json",
          "timeout_minutes": 5
        }
        ```

        An A2A step waits for the agent's answer, up to `timeout_minutes` (default 5), and
        that answer is the step's result: later steps read it with `{{steps.analyze.result}}`,
        and `output_to` and `save_as` work as on any Direct step. Nothing arrives later, so
        don't wait or search working memory for it afterwards. Several A2A steps in one wisp
        are fine, to the same agent or different ones: each starts when the one before it has
        answered, unless they share a `parallel` group (then they run at the same time). An A2A
        step can also use `for_each`, one call per element.

        A failed A2A step says which of three things happened: the agent answered with a
        failure or an error of its own; nobody answered within the timeout; or RockBot
        cancelled the call. Only the first is the agent's failure. A step listed under
        "Steps not run" was never sent at all.

        Use `metadata` to pass per-skill filter/control parameters the target agent
        advertises in its skill description (e.g. `providerId`, `count`, `since`).
        Read the skill description in `list_known_agents` / `get_agent_details` for
        the recognized keys. Don't bury filter values in `message` text — most
        agents won't parse them out. Metadata values may use `{{steps.<id>.result.<path>}}`
        and, in a `for_each` step, `{{item.<field>}}`; what a template inserts arrives as a
        string:
        ```json
        {
          "id": "bluesky_mentions",
          "mode": "Direct",
          "gateway": "A2A",
          "agent": "SocialAgent",
          "skill": "recent-mentions",
          "message": "Recent Bluesky mentions for the user.",
          "metadata": { "providerId": "bluesky", "count": 10 }
        }
        ```

        ### LLM steps

        LLM steps omit the gateway. The wisp LLM is a blank slate — it has no
        knowledge of the user, the agent's personality, prior conversations, or
        any context beyond what you put in the prompt and `input_from` data.
        Write prompts as if briefing a stranger who knows nothing about the situation:
        ```json
        {
          "id": "summarize",
          "mode": "Llm",
          "prompt": "Summarize the key trends and highlight outliers",
          "input_from": "wisp-data/parsed.json"
        }
        ```

        The LLM step's tool scope is automatically built from:
        - The tools the Direct steps call — MCP tools by their typed names, so the step's
          model sees each one with its own schema
        - Tools listed in the top-level `tools` array: a tool name (`web_browse`), a typed MCP
          tool name (`calendar-mcp__get_calendar_events`), or an MCP server name
          (`calendar-mcp`) for all of that server's typed tools
        - Working memory tools (always available)

        Keep the scope small: the wisp model is a small one, and it does best with the few
        tools the step needs.

        ### Data flow between steps

        **`output_to`** — Write step results to a file on the shared volume:
        ```json
        { "id": "fetch", ..., "output_to": "wisp-data/results.json" }
        ```

        **`input_from`** — Read from a file or prior step result:
        ```json
        { "id": "process", ..., "input_from": "wisp-data/results.json" }
        ```

        **Template substitution** — Reference prior step results in params:
        ```json
        { "params": { "data": "{{steps.fetch.result}}" } }
        { "message": "Process file at {{steps.fetch.output_to}}" }
        ```

        Two template forms are supported:

        - `{{steps.<id>.result}}` — inlines the upstream step's entire output string.
          Use when the downstream consumer wants the whole blob.
        - `{{steps.<id>.result.a.b.c}}` — parses the upstream output as JSON and inserts
          the value at the dotted path. Strings are unwrapped; objects and arrays become
          their JSON representation.

        **Constraints on field-path templates — all of these are enforced:**

        - Upstream content must parse as a **JSON object**. Plain text, arrays at the root,
          or invalid JSON all cause the template to fall back to the literal.
        - **No array indexing.** There is no `[0]` syntax. To call a tool once per element
          of an array, use `for_each`. To take the first element, use a `Set` step:
          `"value": { "first": "{{steps.list.result.events}}" }`, then field-path the next
          step's params from `{{steps.<set id>.result.<field>}}`. Picking an element by
          judgment still takes an `Llm` step.
        - **Silent fallback** — if the upstream isn't JSON or the path doesn't resolve,
          the literal `{{steps.id.result.path}}` is passed to the tool unchanged. The
          downstream call will then fail visibly (soft-error detection catches these).
        - **Single-wisp scope.** Templates resolve within one wisp only. Cross-wisp
          references are not supported — wisps in a batch are fully independent.
        - **Static resolution.** You cannot use substitution to generate new steps — the
          step graph is fixed at submission time. Templates only fill in string values
          inside an existing step's params/message/input_from.

        **Inputs** — values that change from run to run go in a top-level `inputs` object,
        and the steps reference them:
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

        - `{{inputs.<name>}}` / `{{inputs.<name>.<field>}}` work in `params`, `metadata`,
          `message`, `prompt`, `input_from` and `output_to`.
        - A value that is **exactly one** reference keeps the input's JSON type: `limit`
          above is the number `10` and `labels` is the array. Inside longer text, strings are
          inserted as written and anything else as its JSON.
        - A reference to an input that isn't in `inputs` fails the wisp **before any step
          runs** (Structural), and the error lists the inputs that exist.
        - Input values are literal. A `{{steps...}}`, `{{inputs...}}`, `{{item...}}` or
          `for_each` alias template inside an input value is refused; put the template in the step.
        - Only values are filled, never property names, and never a Script step's `script`
          source. Give a script its inputs through `"input_data": "{{inputs}}"`, which it reads
          from the `ROCKBOT_INPUT` environment variable.
        - An input can't build a template (`{{steps.{{inputs.id}}.result}}` is refused).
        - `tool`, `server`, `agent`, `skill` and `for_each` are not filled from inputs.
        - When you save a wisp as a skill resource, move its run-specific values into
          `inputs`. Reusing it is then a matter of changing `inputs`, not editing steps.

        **Run a saved wisp by reference** — when a skill has a Wisp resource, don't re-send
        its steps. Name it and give only the inputs you want to change:
        ```json
        { "definitions": [
            { "wisp": "mail/unread.json", "inputs": { "account": "home" } },
            { "wisp": "mail/unread.json", "inputs": { "account": "work", "max": 25 } }
        ] }
        ```

        - `wisp` is `"<skill>/<resource file>"`. The saved definition runs exactly as saved.
        - The saved wisp's own `inputs` are its defaults and the only inputs it accepts: a
          name it doesn't have is refused, and the error lists the ones it has.
        - Only `inputs` and `description` can accompany `wisp`. To change steps, fetch the
          resource with `get_skill_resource` and send the full definition.
        - A missing skill, resource or input stops the whole call before any wisp runs.

        **Conditions (`when`)** — any step (Direct or Llm) can carry a guard. The harness
        evaluates it with zero LLM tokens; false skips the step:
        ```json
        { "id": "check", "mode": "Direct", "gateway": "Mcp", "tool": "tickets__get", "params": { "id": "42" } },
        { "id": "close", "mode": "Direct", "gateway": "Mcp", "tool": "tickets__close", "params": { "id": "42" },
          "when": { "eq": ["{{steps.check.result.status}}", "resolved"] } },
        { "id": "nudge", "mode": "Direct", "gateway": "Mcp", "tool": "tickets__comment",
          "params": { "id": "42", "text": "Still open?" },
          "when": { "ne": ["{{steps.check.result.status}}", "resolved"] } }
        ```

        - **One operator per object:** `eq`, `ne`, `gt`, `gte`, `lt`, `lte` take `[a, b]`;
          `in` takes `[value, list]`; `contains` takes `[text or list, value]`; `exists` and
          `empty` take one operand; `ran` takes an earlier step's id; `and` / `or` take a list
          of conditions; `not` takes one condition.
        - **Operands** are literals or templates: `{{steps.<id>.result.<field>}}`, an
          `{{inputs.<name>}}`, or on a `for_each` step `{{item.<field>}}`. A string that is
          exactly one template has the value's own type. A number and a numeric string compare
          by value, as do a boolean and `"true"` / `"false"`. `gt`/`lt` compare two numbers or
          two strings (ISO dates order correctly as strings).
        - **if / else** is two steps with opposite conditions. **switch** is one step per case,
          each testing the same value. There are no nested blocks.
        - **A condition that can't be evaluated fails the step.** A field that isn't there or
          a step that didn't run is an error, never "false". Use `exists` to ask whether a
          field is present and `ran` to ask whether a step ran. `and` / `or` stop at the first
          deciding branch, so put `ran` first:
          `{ "and": [ { "ran": "close" }, { "eq": ["{{steps.close.result.ok}}", true] } ] }`.
        - **Guard the steps that depend on a guarded step.** A step that uses
          `{{steps.close.result}}` when `close` was skipped fails; give it
          `"when": { "ran": "close" }` (or the same condition).
        - **On a `for_each` step**, a condition that reads `{{item...}}` is a filter: it is
          evaluated per element and the ones it rejects are skipped
          (`{"index": 2, "ok": false, "skipped": true, "reason": "when"}`). A condition that
          doesn't read the element guards the whole step.
        - The batch result names every step and element a condition skipped. Don't report
          their work as done.

        **Derived values (`Set` steps)** — a step with `"mode": "Set"` computes a value from
        earlier steps. No tool is called and no LLM is involved; later steps read it as
        `{{steps.<id>.result}}`:
        ```json
        { "id": "search", "mode": "Direct", "gateway": "Mcp", "tool": "mail__search", "params": { "query": "is:unread" } },
        { "id": "n",      "mode": "Set", "value": { "count": "{{steps.search.result.messages}}" } },
        { "id": "notify", "mode": "Direct", "gateway": "Mcp", "tool": "chat__post",
          "params": { "text": "{{steps.n.result}} unread messages" },
          "when": { "gt": ["{{steps.n.result}}", 0] } }
        ```

        - **`value`** is a literal whose strings may hold templates, or one operator:
          `{ "count": list }` (size of a list, object or text), `{ "first": list }` (first
          element, or null), `{ "coalesce": [a, b, ...] }` (first that resolves and isn't
          null), or any `when` operator, which gives true or false.
        - A string that is exactly one template keeps that value's type. An object or array
          is built member by member, so one Set step can gather fields from several steps:
          `"value": { "id": "{{steps.pick.result.id}}", "account": "{{inputs.account}}" }`.
          This replaces the Llm step that used to be needed just to reshape data.
        - **Each step is set once.** There is no reassignment and no counter to increment.
          `count` of a `for_each` result is the number of elements it was given, including
          the ones that failed or were skipped.
        - **Switch:** compute the value once, then guard one step per case on it.
        - **Rejoining an if/else:** `{ "coalesce": ["{{steps.then.result}}",
          "{{steps.else.result}}"] }` takes whichever branch ran. `coalesce` is the only
          place a template that doesn't resolve is passed over; anywhere else it fails the
          step.
        - A Set step takes `id`, `value`, and optionally `when`, `output_to`, `save_as` and
          `parallel`. No gateway,
          tool, params or `for_each`.

        **Working memory hand-off** — a step's output normally lives under
        `wisp/<wisp-id>/<step>/output` and expires with the wisp. To keep it, name it:
        ```json
        { "id": "search", "mode": "Direct", "gateway": "Mcp", "tool": "mail__search", "params": { "query": "is:unread" },
          "save_as": "shared/mail/unread", "save_ttl_minutes": 240 }
        ```
        and to start a wisp from something saved earlier, read it as an input:
        ```json
        { "description": "Summarize what the last batch found",
          "inputs": { "unread": { "from_wm": "shared/mail/unread" } },
          "steps": [ { "id": "n", "mode": "Set", "value": { "count": "{{inputs.unread.messages}}" } } ] }
        ```

        - **Keys are full paths** with at least one `/`: `shared/...` is visible to every
          context; you can also use your own namespace as `save_to_working_memory` reports
          it. A bare key is refused, because a wisp can't tell whose namespace it means.
        - `save_as` works on Direct (a `for_each` step saves its whole result), Set and Llm
          steps, and on A2A steps. Default lifetime 60 minutes. `{{inputs.<name>}}` may be
          used in the key.
        - `from_wm` can read any key, including the `Output key` of an earlier wisp
          (`wisp/<id>/<step>/output`) while it lasts. That is how one batch feeds the next
          without you copying the data.
        - A key that isn't there fails the wisp before any step runs. The batch result lists
          every key a step saved.
        - A saved entry can be left over from an earlier run. When you need this run's
          result, add a limit: `{ "from_wm": "<key>", "max_age_minutes": 30 }`.

        **Parallel steps (`parallel`)** — consecutive steps with the same `"parallel"` name
        run at the same time, and the step after them starts when all of them have finished.
        Use it when one wisp needs two independent results, then works with both:
        ```json
        { "id": "mail", "mode": "Direct", "gateway": "Mcp", "tool": "mail__search", "params": { "query": "is:unread" }, "parallel": "gather" },
        { "id": "cal",  "mode": "Direct", "gateway": "Mcp", "tool": "calendar__events", "params": { "day": "today" }, "parallel": "gather" },
        { "id": "brief", "mode": "Set", "value": { "unread": "{{steps.mail.result.messages}}", "events": "{{steps.cal.result}}" } }
        ```

        - **A group is two or more consecutive steps.** A name used again further down, or a
          group of one, is refused before any step runs.
        - **A member can't read another member of its group** (a template, `ran`, or
          `input_from` naming its `output_to`): that step is still running. Move the reader
          after the group.
        - **Not on members:** `for_each` (it has its own `concurrency`) and `on_failure`.
          `when`, `save_as` and Set, Direct (A2A included) and Llm steps work as usual; A2A
          members call their agents at the same time, each waiting for its own answer.
        - **Each member writes its own place:** two members with the same `output_to` or
          `save_as` are refused.
        - **Failures:** a member that fails doesn't stop its siblings. When the group has
          finished, the wisp fails at the first failed member; the batch result names the
          members that completed and every other member that failed. Steps after the group
          don't run.
        - **Writes:** a group can hold several state-changing steps. They run in no fixed
          order, and each is still checked (and may ask for approval) on its own. Only group
          writes that don't depend on each other.
        - `on_failure: skip_to` may jump to a group's first step, not into the middle of one.
        - **Which to use:** independent work whose results nothing combines → separate
          definitions of one batch. Independent fetches a later step of the same wisp uses →
          a `parallel` group. The same call for each element of a list → `for_each`.

        **Transition patterns:**
        - `Direct → Direct`: Data passes via files on the shared volume
        - `Direct → Llm`: Harness reads file, chunks into working memory if large
        - `Llm → Direct`: Harness writes LLM output to shared volume
        - `Llm → Llm`: Data stays in working memory, no file round-trip

        **Worked example — find an event and get its details:**

        The pattern is list → LLM-pluck → fetch. The middle `Llm` step reads a JSON
        blob and outputs a small top-level object whose keys match the downstream
        step's required params.

        ```json
        {
          "description": "Find 'Microsoft AI Demonstration' and fetch its details",
          "steps": [
            {
              "id": "list",
              "mode": "Direct",
              "gateway": "Mcp",
              "tool": "calendar-mcp__get_calendar_events",
              "params": {
                "accountId": "xebia",
                "timeZone": "America/Chicago",
                "startDate": "2026-04-23",
                "endDate": "2026-04-23"
              },
              "output_to": "wisp-data/events.json"
            },
            {
              "id": "pick",
              "mode": "Llm",
              "prompt": "From the events JSON, find the event whose subject is 'Microsoft AI Demonstration'. Return ONLY a single JSON object with string fields accountId, calendarId, eventId — no prose, no code fences.",
              "input_from": "wisp-data/events.json",
              "output_to": "wisp-data/target.json"
            },
            {
              "id": "details",
              "mode": "Direct",
              "gateway": "Mcp",
              "tool": "calendar-mcp__get_calendar_event_details",
              "params": {
                "accountId":  "{{steps.pick.result.accountId}}",
                "calendarId": "{{steps.pick.result.calendarId}}",
                "eventId":    "{{steps.pick.result.eventId}}",
                "timeZone":   "America/Chicago"
              }
            }
          ]
        }
        ```

        Note how `pick`'s output shape is chosen so `details`'s field-paths match
        directly. If `pick` returned a nested object like `{"event":{"id":"..."}}`, the
        field-paths would need to be `{{steps.pick.result.event.id}}` etc.

        ### Error handling

        **`on_failure`** — Define fallback behavior for Direct steps:
        ```json
        {
          "id": "risky",
          ...,
          "on_failure": { "action": "skip_to", "skip_to": "fallback_step" }
        }
        ```
        Default is `"abort"` — the pipeline stops and returns the error.

        In a batch, a failed wisp does NOT affect other wisps. All wisps run to
        completion regardless of individual failures.

        ### Failure classification

        Every failure is automatically classified:
        - **Structural** — Wrong tool name, missing params, bad gateway config (fix your definition)
        - **External** — Timeout, service unavailable, rate limit (transient, retry may help)
        - **Data** — Unexpected format, empty results, schema mismatch (fix assumptions)
        - **Judgment** — LLM step picked wrong result or missed data (refine the prompt)

        ### Retrying a failed wisp

        When you re-run work that already ran, give the earlier run's id as `retry_of` on its
        definition: `"retry_of": "wisp-0123abc"`, the id its result reported. The run is then
        shown as a retry of it — linked in the activity panel and the run history — instead of
        standing as another unrelated run, and the history shows the recovery, not just the
        failure. Without it, a successful run of the same definition shortly after a failure is
        linked to that failure automatically; an id you give wins. Leave `retry_of` off for new
        work.

        ### Failure modes you will see

        Three concrete patterns appear in batch output when a wisp step fails. Read the
        message — it tells you exactly what to fix.

        **Schema validation rejected the params before the call.** The validator read
        the target tool's parameter schema from the registry and the supplied `params`
        didn't match:

        ```
        - `wisp-xyz`: "Fetch events" [failed] (12ms)
          Error (Structural): Params for calendar-mcp/get_calendar_events did not match
          the tool's schema. Missing required field(s): accountId, timeZone. Expected shape:
            accountId: string (required)
            calendarId: string
            timeMin: string
            timeMax: string
            timeZone: string (required)
          Tool: calendar-mcp/get_calendar_events
        ```

        Fix: add the missing fields to `params`. The expected shape is right there —
        you don't need to call `mcp_get_service_details` again.

        **Server returned a soft error.** The MCP call succeeded at the transport level
        (HTTP 200) but the server's JSON body contained an `error` field. The runner
        surfaces these as step failures instead of letting the error text propagate into
        the next step's input:

        ```
        - `wisp-xyz`: "Fetch events" [failed] (13ms)
          Error (Structural): accountId is required
          Tool: calendar-mcp__get_calendar_events
        ```

        Fix: usually the same as above — add the missing field. Soft errors commonly
        appear when the server enforces a conditional requirement that isn't in the
        declared JSON schema (e.g. "accountId required unless calendarId provided").

        **Template failed to resolve, and the downstream call choked on the literal.**
        You wrote `{{steps.pick.result.eventId}}` but `pick`'s output wasn't a JSON
        object with an `eventId` key. The literal `{{...}}` string went to the tool,
        which returned a soft error:

        ```
        - `wisp-xyz`: "Fetch details" [failed] (8ms)
          Error (Data): Event '{{steps.pick.result.eventId}}' not found
          Tool: calendar-mcp__get_calendar_event_details
        ```

        Fix: check what the upstream step actually produced (the batch summary shows
        each step's output). Common causes — the `Llm` pick step wrapped its JSON in
        code fences or prose, or the shape is nested (`{"event":{...}}` instead of the
        flat object you templated against). Tighten the `Llm` step's prompt to emit
        ONLY a bare JSON object with the exact keys you reference downstream.

        ### Best practices

        1. **Maximize Direct steps.** Every Direct step costs zero LLM tokens.
        2. **Use LLM steps only for judgment.** Selection, filtering, summarization,
           interpretation — anything that requires understanding content.
        3. **Use output_to/input_from for cross-step data.** Don't try to pass large
           data through template substitution.
        4. **Scripts can read/write the shared volume directly.** Use file paths like
           `/rockbot/shared/wisp-data/file.json` in your Python scripts.
        5. **Keep descriptions specific.** The description is used for retry detection
           and failure pattern analysis across sessions.
        6. **Batch independent work.** When you need multiple unrelated data fetches,
           put them in a single `spawn_wisps` call to run concurrently.
        7. **Use `for_each` for data-dependent fan-out.** One call per element of a list a
           step returned is a `for_each` step — not an `Llm` step making N tool calls, and
           not N hand-written steps.
        8. **Save working wisps as skill resources.** When a wisp you authored succeeds
           and the task could come up again, save the definition that ran as a `Wisp`-type
           resource on the relevant skill. Do this whether or not it needed debugging;
           skip only true one-offs. Use `promote_skill_asset`: it adds the one resource
           and leaves the rest of the skill alone (`save_skill` with `resources` replaces
           them all). Workers can't save; they report the wisp as a converged pattern. Future
           sessions then run the proven pipeline by reference
           (`{ "wisp": "<skill>/<file>", "inputs": { ... } }`) instead of rebuilding it and
           repeating its schema, template and judgment mistakes.

           **Author for reuse.** Put run-specific values (account, dates, query) in
           `inputs` when you write the wisp, so the definition that succeeds is the one
           you save. Then add a line to the skill saying which step runs the wisp and
           which inputs to set.

           **Check before you author.** The skill index injected at session start shows a
           compact `[Wisp, ...]` tag after each skill that has saved resources. If a skill
           relevant to your task already shows `[Wisp]`, call `get_skill` to see the
           manifest and run the wisp by reference with the inputs you need. Fetch it with
           `get_skill_resource` only when its steps need changing, and save the changed
           definition back under the same filename. No tag means no saved wisp on that
           skill; author as normal and save the working result back.

        ### Example: Parallel data gathering

        ```json
        {
          "definitions": [
            {
              "description": "Fetch calendar events for today",
              "steps": [
                {
                  "id": "get_events",
                  "mode": "Direct",
                  "gateway": "Mcp",
                  "tool": "google-calendar__gcal_list_events",
                  "params": { "time_min": "2024-01-15T00:00:00Z", "time_max": "2024-01-15T23:59:59Z" },
                  "output_to": "wisp-data/calendar.json"
                }
              ]
            },
            {
              "description": "Search recent emails from team",
              "steps": [
                {
                  "id": "search",
                  "mode": "Direct",
                  "gateway": "Mcp",
                  "tool": "ms365__outlook_email_search",
                  "params": { "query": "from:team newer:1d", "max_results": 10 },
                  "output_to": "wisp-data/emails.json"
                }
              ]
            },
            {
              "description": "Check project build status",
              "steps": [
                {
                  "id": "status",
                  "mode": "Direct",
                  "gateway": "Web",
                  "tool": "web_browse",
                  "params": { "url": "https://ci.example.com/api/status" }
                }
              ]
            }
          ]
        }
        ```

        All three wisps execute concurrently. Total wall-clock time equals the
        slowest wisp, not the sum. Each costs zero LLM tokens (all Direct steps).
        """;
}

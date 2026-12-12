# Phase 3 plan: operations

**Status: plan, 2026-12-12.** Phase 3 of the design in RockBot's
[design/mini-rockbot.md](https://github.com/MarimerLLC/rockbot/blob/main/design/mini-rockbot.md),
using RockBot's [long-running operations](https://github.com/MarimerLLC/rockbot/blob/main/design/long-running-operations.md)
design for the record and the
[phase 0 bridge audit](https://github.com/MarimerLLC/rockbot/blob/main/design/mini-rockbot-bridge-audit.md)
as the porting guide. Each stage below is one pull request.

## Goal

Remote work that finishes later, and questions that wait for a person, without a runner having
to stay alive for them. This phase passes these parity checklist items:

| # | Scenario | Passes when |
|---|---|---|
| 6 | Schedule in local time while travelling; result visible to the user | Fires at the right local time; the result reaches the user |
| 9 | Organize a scheduler poll, watch it, act on the milestone as instructed | Acts on the final vote without being reminded |
| 10 | Research as an MCP task with a hand-back question | The question reaches the user, the answer resumes the task, the result arrives |
| 11 | A background run sets a watch and exits; the watch fires later | The change carries the original instructions; the user's session can list and stop the watch |

**Budget.** After phase 2 the bridge is about 3,500 of its ~8,000 lines and everything else about
4,200 of ~6,000. The audit puts the transplanted watch and task core at about 1,300 lines and the
elicitation policy code at about 720; with the ledger, delivery and tools, phase 3 should add
2,500–3,000 to the bridge and 600–900 to the rest. Going well past that is a finding.

**Models for live tests:** `strong` and `local` (qwen4), scored separately, as in phase 2.

## What phase 3 builds

### The operation record

One durable record for remote work in flight, kept by the bridge in its own SQLite database
(`/data/operations.db`, owner-only, like `approvals.db`). The bridge is the only part that talks to
MCP servers, so it is the only part that can observe them; the kernel hears about operations as
inbox events.

| Field | Purpose |
|---|---|
| `id` | `op-` plus 8 hex characters. The only id the model, scripts and the user see |
| `kind` | `call`: one outcome. `watch`: a change per event until stopped or expired. `question`: a server's question waiting for the user |
| `server`, `tool` / `uri` | What it is on: the tool of a task call, the resource of a watch |
| `remote` | Adapter state: the server's task id, the watch's last content hash |
| `status` | `running`, `waiting-for-input`, `completed`, `failed`, `cancelled`, `timed-out`, `lost`; a watch is `active` until `ended` |
| `session`, `run` | The owner: the session to tell, and the run that started it (for the record and for echo suppression) |
| `purpose` | One line on what it is for, given at start |
| `instructions` | For a watch: what to do on a change (see [Instructions](#instructions)) |
| `arguments` | The redacted arguments that started it (the approval gate's redaction) |
| `created`, `deadline`, `renew`, `expires`, `ended`, `delivered` | Timing; `delivered` marks the outcome as accepted by the Host |
| `result` | The ending: the call's result, or why there is none. Kept in the ledger (stage 3.1) |

Deliberate differences from RockBot's design, which is written for RockBot's bus and wisps:

- **No continuations that run saved workflows.** A watch carries instructions; a call's outcome
  goes to its owner, which decides. Chains come from the model starting another operation. Mini
  has no wisps; scripts are files the model runs.
- **Approvals stay their own table.** They are built and tested (stage 2.5) and have a different
  life (one decision, then one run). `minirockbot ops` lists both.
- **Handover is one step.** When a background run session finishes, the Host tells the bridge
  (`POST /operations/handover {from, to}`), and the run's open operations pass to its parent
  session. A watch that would duplicate one the parent already has on the same server and
  resource is ended. This replaces RockBot's lazy hand-over and fold-back (#855, #865).

### Delivery

Outcomes reach the kernel through the Host's `/internal/events`, as approval results do now
(bridge token only, known sessions only, retried until delivered):

- `operation-result`: a task call ended. The text names the operation, the tool, when it started
  and the outcome, with the result labelled as data from the server and cut at 20,000 characters,
  as an approved call's is (stage 3.1). The whole result stays in the ledger.
- `watch-change`: a watched resource changed. The stored instructions are quoted with who gave
  them; the new content is written into the inbox and labelled as data.
- `question`: a server asks the user something (see [Questions](#questions)). The model sees
  that a question is waiting and for what; it cannot answer it.

An event to a session the Host no longer knows goes to the well-known `operations` session (a
notification-feed session like `schedule`, with its own runs), so nothing is dropped. With
handover in place this should be rare; it covers a session deleted by hand.

### Instructions

A watch's instructions run later with nobody watching, so the bridge records who gave them, and
the delivery quotes them that way:

- Given in a run that a user message started, or in a background run spawned from one: the
  user's words.
- Given in a schedule, event or other run: the agent's own note, quoted as such. The model is not
  told to treat it as the user's request.

The kernel tool passes this (it knows the run's inputs); a script calling the bridge directly
cannot set it. Each consequential action a watch's run takes still goes through the approval gate;
instructions are not an approval.

### Questions

Two kinds, both answered only by the user, never by the model (the audit's policy gap: a
decision settles only from the answer to that question, by its id):

- **Hand-back of server elicitation.** A server's form request during a call or a task becomes a
  `question` operation, delivered to the owner session as an event and pushed to the phone. The
  user answers with `minirockbot answer ID` (a prompt per field, or `--decline`), through the Host
  to the bridge, which validates the answer against the schema with no coercion and returns it to
  the server. Ported policy: credential-shaped fields decline the whole form unseen; a server
  must be granted hand-back in its own configuration (`Elicitation: "ask-user"`, default off, and
  then not advertised); the call's timeout pauses while the question waits; URL-mode links go to
  the user only, never to the model or the logs. A plain call that asks a question returns
  "waiting for the user's answer, operation op-…" to its caller and finishes in the background like
  a task; the SDK cannot resume such a call across a restart, so after one it is reported `lost`
  with a notice (lesson 31).
- **`ask_user` (kernel tool).** The model asks the user a question from a run nobody is watching
  (a schedule, a background run, an event). It is a `question` operation in the bridge's ledger,
  like a server's (one store, one `answer` path, one push), and the run ends. (Stage 3.2 moved it
  from the kernel to the ledger.) `minirockbot answer ID` sends the reply to the asking session as an
  `answer` event. In a chat the model just asks in its reply; the tool says so.

### Tools and commands

| Where | What |
|---|---|
| Kernel tool `watch` | `set` (server, resource, purpose, instructions; setting it again changes the instructions and renews it), `list`, `stop` |
| Kernel tool `ask_user` | Ask the user a question from a run nobody is watching |
| `mcp_call`, `rb mcp call` | Unchanged; a task-capable tool's call may come back as "started, operation op-…" |
| `rb ops list`, `rb ops cancel ID` | Operations of the calling session (and its runs) |
| CLI | `minirockbot ops [--all]`, `minirockbot cancel ID`, `minirockbot answer ID` |
| Host | `GET /operations`, `POST /operations/{id}/cancel`, `POST /operations/{id}/answer`, forwarded to the bridge; `GET /questions` and answers for `ask_user` |

No `list_operations` tool for the model: `rb ops` and `watch list` cover it. A tool is added only
if a checklist item fails without one.

## Port, rewrite, drop

From RockBot `main` (dee954a), per the audit:

- **Port nearly verbatim:** the watch stream loop with notification handling, catch-up, reopen and
  the OAuth recycle (`McpBridgeService.Watches.cs`, roughly 367–1195); task start, poll, answer,
  resume and cancel (`McpBridgeService.Tasks.cs`, roughly 88–448 and 620–756);
  `McpElicitationSchemaValidator` and the credential-field policy; `McpRecentCalls` (echo
  suppression); the -32042 scrubbing. With their tests: `McpWatchesEndToEndTests`,
  `McpTasksEndToEndTests`, `UrlElicitationEndToEndTests`, `PendingQuestionLedgerTests`.
- **Rewrite small:** the ledger, caps, deadlines, renewal and expiry as one piece of operations
  code; delivery through `/internal/events`.
- **Drop:** `McpTaskResultHandler`, the lazy hand-over and fold-back, working-memory keys, the LLM
  question responders, chat forms.

The lessons the audit lists for watches (18–24), tasks (25–28) and elicitation (29–37) are the
review checklist for these stages.

## Stages

| Stage | Contents | Checklist |
|---|---|---|
| 3.1 | The ledger and MCP tasks: `operations.db`, task-capable calls sent as tasks (the `ModelContextProtocol.Extensions.Tasks` package), write-ahead before "started", poll at the server's interval, per-server deadline that cancels and reports `timed-out`, resume or `lost` after a restart, results kept and delivered as `operation-result`, handover on a run's end, `GET /operations` and cancel, `rb ops`, `minirockbot ops` and `cancel`; a slow task tool on the test MCP server | (10 without a question) |
| 3.2 | Questions: elicitation hand-back as `question` operations, push, `minirockbot answer`, schema validation and the credential policy, timeout pause, plain calls finishing in the background, URL-mode links; `ask_user`; the test MCP server's task asks a question | 10 |
| 3.3 | Watches: the `watch` tool, a hand-rolled `subscriptions/listen` client (reopen, catch-up, debounce, hash, at-least-once delivery), renewal and maximum lifetime, echo suppression, reopen on token refresh, instructions with who gave them, `watch-change` delivery, handover with duplicates ended; a poll resource on the test MCP server whose status changes on votes | 9, 11 |
| 3.4 | Item 6, scenario first: schedules already take a time zone, so the scenario runs before anything is built, and code or prompt changes follow only from what it shows. The `operations` fallback session | 6 |
| 3.5 | Scenarios for items 6, 9, 10, 11 on `strong` and `local`; the scorecard; items 1–5, 8, 15, 19 and 20 again as regression | 6, 9–11 |

All five stages are done; the results are in the [scorecard](scorecard.md).

Each stage gets the same treatment as phases 1 and 2: unit and end-to-end tests, a live check on
both models, a code review, CI, squash-merge.

## What needs Rocky

- **Nothing new is required to build phase 3.** The scenarios use the test MCP server as the task,
  question and poll server.
- **Item 9 against the real scheduler** (optional): it sends invitations to real people, so a live
  run needs Rocky to pick the participants. The scenario uses a stand-in poll on the test server.
- **The phase 2 list still stands:** a lasting Anthropic key, a real ntfy server and topic with the
  phone subscribed, a Foragent key, and Google sign-in on the aggregator.

## Not in phase 3

- A2A, outbound and inbound (phase 4), and A2A push callbacks.
- The MCP Events extension (SEP-3415) and webhooks: no C# implementation exists, and no checklist
  item needs it yet.
- Continuations that run saved workflows (see above).

## Risks

1. **`subscriptions/listen` is hand-rolled.** SDK 2.4.1 has the types and the server side, not the
   client. The ported loop was written against 2.2.0; the server-side handler in 2.4.1 is what the
   tests run against, which is also the first check that the two agree. Checked in stage 3.3: a
   stateless 2.4.1 server needs its own `SubscriptionsListenHandler` (the default completes at once
   and grants nothing), and it answers an unknown method with HTTP 404 and the JSON-RPC error as
   the body, not a JSON-RPC error, so the client treats both as "not offered". The OAuth recycle
   was not ported: a stream is reopened at least every `ListenMaxMinutes` (20), well inside an
   access token's life, and one the server ends early is reopened with a fresh token.
2. **Questions inside tasks.** In SDK 2.2.0 a task whose tool throws `InputRequiredException`
   failed, so task servers had to ask through `ElicitAsync` (lesson 27). Checked on 2.4.1 in
   stage 3.2: a task's `ElicitAsync` shows as `input_required` on `tasks/get` and is answered with
   `tasks/update`, so it survives a restart of the bridge. A plain call on a stateless server asks
   through MRTR (`InputRequiredException`), which the SDK client resolves through its elicitation
   handler inside the call; `ElicitAsync` in a plain call fails there ("not supported in stateless
   mode").
3. **Restarts lose parked plain calls.** MRTR cannot be resumed across a restart (csharp-sdk#1985).
   Such a call is reported `lost` with a notice; only task calls survive.
4. **Acting on events the model was not told about** (design risk 3). Item 9 measures it: the
   instructions travel with each change, and nothing else nudges the model.
5. **qwen4 and events.** Phase 2 showed qwen4 handling approval results as events. Watches put
   more weight on that path; the scorecard records it per model.

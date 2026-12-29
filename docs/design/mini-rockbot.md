---
title: "Mini-RockBot: the design"
parent: Project history
nav_order: 1
---

# Mini-RockBot: a minimal harness with RockBot's guarantees

**Status: accepted for an experiment; phase 0 done, phase 1 starting (2026-12-11).** The build
happens in a separate repository (decision 2). The
phases at the end are the suggested order of work, and the parity checklist is how the experiment
gets judged.

## Summary

Minimal coding harnesses such as Microsoft Freehand give a capable model a shell, a workspace and
very little else, and still get good results. The model does the work that a larger harness would
put in code. This proposes testing whether the same holds for RockBot: an agent that is **at least
as capable as RockBot today** and keeps the same principles (the model never holds a credential;
MCP and A2A are the integration surfaces; MCP and A2A can call back in), but has a much smaller
implementation, because the model takes over what RockBot's scaffolding does today.

The proposal splits RockBot into two halves:

- **What stays code.** These pieces keep the agent safe, keep it running when no model call is in
  flight, and keep its state durable: credentials, inbound events, the approval gate, budgets, the
  sandbox, the operations ledger. A model cannot replace them, and a minimal harness still needs
  them.
- **What the model takes over.** These pieces exist because models got confused, forgot, or made
  bad tool calls: tool-argument repair, tier routing, per-model prompts, context trimming, the wisp
  DSL, the skill and memory machinery, the nudges. A strong model with a shell and a filesystem can
  do most of that work.

The central move is the one Freehand makes: **a sandboxed shell plus a workspace of files**, with
one addition: an `rb` command inside the sandbox that sends MCP and A2A calls through the bridge.
The bridge holds the credentials and applies the approval gate, so scripts can call any tool
without ever seeing a key, and cannot get around the gate.

The outcome is useful either way. If mini-RockBot reaches parity, it is a candidate successor. If it
does not, each checklist item it fails shows which piece of RockBot's scaffolding is still earning
its keep, and the items it passes show what RockBot could delete.

## Why now

- **Freehand.** It works well as a coding tool with minimal support for the model. Its authors also
  report that weaker models do better in traditional harnesses, which matters for cost (see
  [Risks](#risks)).
- **The 2026-12-09 harness bake-off** (OpenCode vs Freehand, both driving the local
  `qwen4-35b-a3b` model on issues #947–#949): Freehand on a 35B-total, 3B-active local model
  produced the change that was merged as #950. That was a coding task, where the compiler and tests
  check the model's work; an assistant has weaker checks, but it is evidence that a minimal harness
  is not only for the largest models.
- **qwen4 in daily use.** Rocky's experience since the bake-off is that qwen4 is comparable to
  frontier models, at least for coding. If that carries over to assistant work, a minimal harness
  running on a local model removes most of the per-token cost that shaped RockBot's tiering. That
  is a hypothesis for the checklist to test, not an assumption (see [Risks](#risks)).
- **RockBot's own size.** The numbers below are what a year of making the agent robust produced.
  Much of it is the right code. Some of it is compensation that newer models may not need.

## RockBot today, by the numbers

Measured on main at cd141aa (2026-12-11), C# only, excluding `bin`/`obj`, physical lines
(blank lines included; the first version of this table counted non-blank lines):

| | Lines |
|---|---|
| `src/` (51 projects) | ~169,000 |
| `tests/` | ~156,000 |
| `RockBot.Host` | ~52,300 |
| `RockBot.Agent` (incl. most of the MCP bridge) | ~23,900 |
| MCP bridge (`RockBot.Agent/McpBridge`, `RockBot.Tools.Mcp`, the two MCP handlers) | ~26,500 |
| `RockBot.Wisp` | ~10,400 |
| `RockBot.A2A` | ~6,600 |
| `RockBot.Subagent` | ~5,100 |

The agent's seeded directive files (`src/RockBot.Agent/agent/*.md`, including the dream-pass
prompts) total about 166,000 characters. As of 2026-10 the first LLM call of a fresh session was
about 120,000 characters: the system prompt plus 59 tool schemas.

## Where the line falls

### Stays code

| Concern | Why the model cannot take it over | RockBot today |
|---|---|---|
| Credentials, OAuth sign-in and refresh | The principle is that the model never holds a key | `McpBridge/Auth`, `mcp-oauth.md` |
| Inbound events: MCP watches, MCP task results, elicitation, A2A updates, schedule fires, inbound A2A | Something has to be awake when no model call is running | `McpBridge/Watches`, `Tasks`, `Handback`, `RockBot.A2A`, scheduling |
| Durable operations ledger | Work outlives the run, the session and the pod | `long-running-operations.md` (proposed) |
| Approval gate | A safety boundary cannot depend on the model policing itself | `action-gate-approvals.md`, #871 |
| Budgets and iteration caps | Same reason, and it is the user's money | #757, usage ledger (#834) |
| Sandboxed execution | Model-written code must not run in the host | `RockBot.Scripts.*` |
| User channel and push | Protocol plumbing | AG-UI (#794), ntfy (#881, #896) |
| Per-session serialization of turns | Races here cause duplicated actions (#905) | `IAgentWorkSerializer` |

### Model takes over

| RockBot subsystem | What replaces it |
|---|---|
| Tool-argument repair (#782, #927), MCP mechanical recovery, arg guards | Nothing; the model reads the error and retries. Re-add only on checklist evidence |
| Tier routing, thread floors, per-model prompt files (#730) | The model per run is chosen explicitly (by the user, a schedule, or the model when it spawns a run) |
| Tool-result trimmer, stash, chunk eviction (#801, #803), out-of-window recall (#530) | Large results go to files; the model greps them. History stays on disk |
| Wisps (#899, #901, #914, #949) | Scripts in the sandbox calling `rb mcp` / `rb a2a`. A saved script reruns with no tokens |
| Skill injection, unload rules, `Requires` links, dream / optimize / gap passes (#910) | `skills/*/SKILL.md`; the index is in the prompt and the model reads bodies on demand. Upkeep is a scheduled prompt |
| Long-term memory store, hybrid search, tags, merge chains, observation framework | `memory/*.md` with a `MEMORY.md` index in the prompt, plus grep |
| Saved responses (#418) | Files in `results/`; replies the user bookmarks in the web UI are kept by the Host (`/saved`) |
| Subagents, workers, wisps as three kinds of runner | One primitive: start a background run with a prompt and a model |
| Plan / task-list tools (#921) | A file, if the model wants one |
| Completion evaluator, synthesis gates, WispNudge, duplicate-fetch notes, capability-claim notes | Dropped at first. Each comes back only if a checklist item fails without it |

`AgentLoopRunner.RunAsync` (the single LLM entry point, see `CLAUDE.md`) shows the split in one
place: its iteration budget and metrics stay code; its reasoning scaffolding, completion
evaluation, hallucination and capability-denial nudges and context trimming are on this side of
the line.

Some of the nudges will come back, and that's fine. The rule is that scaffolding is added in
response to an observed failure on the checklist, never in advance.

One lesson from #530 carries over as a principle: **cheap structural cues are kept**. A one-line
note from the kernel ("42 earlier turns of this session are in `sessions/blazor.jsonl`") costs
almost nothing, and models act on cues more reliably than on a standing instruction to remember to
look.

## Architecture

```
            user channel (AG-UI)        inbound A2A        schedules
                     │                       │                 │
                     ▼                       ▼                 ▼
              ┌──────────────────── event inbox (durable) ────────────────────┐
              │  per-session serializer → model loop → tools                  │
              │                    kernel                                     │
              └──────┬─────────────────────┬───────────────────────┬──────────┘
                     │                     │                       │
              ┌──────▼──────┐      ┌───────▼────────┐      ┌───────▼────────┐
              │   sandbox   │─rb──▶│     bridge     │─────▶│ MCP servers,    │
              │ shell +     │      │ creds, OAuth,  │      │ A2A agents      │
              │ /work       │      │ gate, ledger   │◀─────│ (callbacks)     │
              └─────────────┘      └────────────────┘      └────────────────┘
```

RockBot's [architecture](https://github.com/MarimerLLC/rockbot/blob/rockbot-v1/design/architecture.md) rejected the single tight loop for its isolation and
reliability problems. This design keeps the loop simple but keeps the isolation: the sandbox and
the bridge are separate processes, the model's code never runs in the kernel, and credentials live
only in the bridge.

### Kernel

The kernel is the one part to build carefully. It has three pieces:

1. **Event inbox.** A durable queue of events: user messages, schedule fires, watch changes, MCP
   task results, elicitation requests, A2A status changes and input requests, inbound A2A
   requests, results from background runs, approval decisions. Each event names a session and, if
   it settles one, an operation.
2. **Per-session serializer.** One turn at a time per session. An event that arrives while the
   session's turn is running is **appended to that turn at the next model step** as a message,
   not started as a turn of its own. That is how the #905 race (a result turn started beside the
   turn that was still waiting for it, which then dispatched the task again) is avoided by
   construction.
3. **Model loop.** Call the model, run the tools it asks for, repeat, under an iteration cap and a
   spend cap. When the context nears its limit, the model is asked to compact its own history; the
   full history stays on disk.

Session kinds: user sessions (one per client thread), run sessions (background runs), schedule
sessions, inbound A2A sessions, and the `operations` session for outcomes whose starter is gone
(decided in [long-running operations](https://github.com/MarimerLLC/rockbot/blob/rockbot-v1/design/long-running-operations.md)).

### Bridge

The bridge holds every credential and is the only way out to MCP servers and A2A agents, for the
model's tool calls and for scripts in the sandbox alike. It:

- connects to MCP servers, runs OAuth sign-in and refresh, keeps `subscriptions/listen` streams
  open, and polls or receives MCP task and A2A task updates;
- applies the approval gate to every call, whether the model or a script made it;
- writes every remote piece of work to the **operations ledger** (as designed in
  [long-running operations](https://github.com/MarimerLLC/rockbot/blob/rockbot-v1/design/long-running-operations.md): one record for MCP tasks, A2A tasks and
  watches, owned by a session; when a run ends, its open operations pass to the session that
  started it, which is the #855/#865 lesson);
- turns callbacks into inbox events.

Phase 0 recommends rewriting it small against the SDK and porting selected parts nearly
verbatim; see [Phase 0 findings](#phase-0-findings) and the
[bridge audit](mini-rockbot-bridge-audit.md).

### Sandbox and workspace

A container with a shell, Python, and the `rb` command, and the workspace mounted at `/work`. No
credentials. Network access only to the bridge and the kernel's web-fetch service (see
[Risks](#risks)).

```
/work
  AGENTS.md            standing instructions the model maintains (loaded every turn)
  memory/MEMORY.md     index loaded every turn; one fact per file beside it
  skills/<name>/SKILL.md, plus scripts and assets
  scripts/             saved, rerunnable scripts (what wisps are today)
  results/             finished results worth keeping
  sessions/            per-session history, JSONL (read-only mount)
  inbox/               large event payloads, written by the kernel
```

Things the model must not change live **outside** `/work` and are not mounted: autonomy rules,
the bridge's server list and credentials, budgets, the kernel's own prompt. The model can propose
changes to them (as #880 does today for autonomy rules) but cannot make them.

`rb` examples, for flavor rather than as a spec:

```
rb mcp search "calendar events"
rb mcp call github list_issues '{"owner":"rdl","repo":"rockbot","state":"open"}'
rb a2a send social-agent "Draft a reply to the thread in inbox/evt-123.json"
rb ops list --mine
```

### Tools the model sees

About ten, against 59 today:

| Tool | Purpose |
|---|---|
| `shell` | Run a command in the sandbox |
| `read`, `write`, `edit` | Files in `/work`; dedicated tools because edits through a shell are error-prone |
| `mcp_search`, `mcp_call` | Find and call MCP tools without going through a script |
| `a2a_send` | Send to an A2A agent, or continue a task that is waiting for input |
| `spawn` | Start a background run with a prompt and a model; its result comes back as an event |
| `runs` | List the background runs this session started, send one a message, or stop one |
| `ask_user`, `notify_user` | Ask a question that parks until answered; send an out-of-band notification |
| `schedule` | Create, list, update, pause, resume, gate or cancel a schedule (cron or one-shot, in home or local time) |
| `watch` | Watch an MCP resource with instructions for what to do on a change |

`mcp_call` and `rb mcp call` go through the same bridge path, so a gate decision, an operation
record or a hand-back question is the same whichever one made the call.

### Approvals

The bridge classifies each MCP call from the tool's annotations, with per-tool overrides in
config. RockBot uses `readOnlyHint` and `destructiveHint` today (#884), with the spec defaults when
a hint is missing, and does not trust annotations from model-registered servers or an
aggregator's proxy tools. It does not use `openWorldHint`; whether mini does is open. A call that
needs approval becomes an `approval` operation, the user gets a push (#881), and the call runs when
the user approves. Autonomy rules (#871) are a file the user edits; the model may propose rules but
never sets them (#880).

A script that hits the gate gets back the operation id and stops; the model decides whether to
wait for the decision or move on. Whether a script may instead block for a short time is open.

### Models and cost

- Models are named aliases in config (`strong`, `cheap`, `local`). A user session, a schedule or a
  `spawn` call picks one. There is no automatic routing. An alias may name ordered `Fallbacks` that
  answer when it fails (unavailable, rate limited, out of quota), as v1's Balanced chain did (#974).
- A small, stable system prompt and about ten tool schemas should cache much better than RockBot's
  current first call.
- Spend caps per run and per day are enforced by the kernel. The usage ledger (#834) is kept: it is
  cheap and it is how the experiment gets measured.
- Native Anthropic for prompt caching; OpenAI-compatible for local models such as qwen4.

## Risks

1. **Cost.** Freehand's results come from a frontier model with a person at the keyboard. RockBot
   runs scheduled work around the clock, and the cost series (#844–#848) started with a single
   $12.74 patrol run. Prompt caching and saved scripts help. A local model such as qwen4 could
   remove most per-token cost, and Rocky finds it comparable to frontier models for coding. Two
   things are untested: whether that holds for assistant work, where nothing like a compiler checks
   the result, and whether the local server's capacity (two parallel slots today, `np=2`) keeps up
   with an always-on agent whose user sessions, schedules and background runs can overlap. By Freehand's own account, weaker models do better with more
   structure, so a model that falls short may bring some scaffolding back. The checklist measures
   this directly (item 21, and open question 6).
2. **Verification.** In coding, the compiler and tests check the model's work. An assistant has no
   such check, which is why RockBot grew a completion evaluator. Dropping it is a bet the
   checklist has to confirm.
3. **Acting on events the model was not told about.** #778: the agent organized a scheduler poll
   and never watched it, because nothing told it to. A skill fixed that. Expect a few failures of
   this kind that need a skill or a targeted note.
4. **Prompt injection.** Keeping keys out of the model does not stop it misusing a tool because an
   email told it to. The gate is the defense and stays code. Data exfiltration through web
   requests is the same exposure RockBot has today; it does not get worse, and the sandbox's
   network access is limited to the bridge and the kernel's fetch service.
5. **The rewrite trap.** RockBot's plumbing encodes many hard lessons (OAuth probe quirks, watch
   echo suppression, stream reopen on token refresh, hand-back between runs). A rewrite that
   loses them repeats the year. The parity checklist names them for that reason, and phase 0 is
   reading the bridge before deciding to rewrite it.
6. **Scope creep.** RockBot also has products around the agent: the Blazor UI, introspection, the
   research agent, the advisor council. Mini-RockBot reuses those over MCP and A2A or leaves them
   out; it does not rebuild them.

## Parity checklist

Each item names the RockBot work it comes from. An item passes when mini-RockBot does the same
thing with no help beyond what a user would normally give. Each run records pass/fail, tokens,
cost, wall time and how many times the user had to step in.

| # | Scenario | From | Passes when |
|---|---|---|---|
| 1 | Multi-turn chat with tool use, across an agent restart | basics | The conversation continues after the restart with no lost turn |
| 2 | Long session past the context window; ask about an early detail | #530 | The detail is recalled correctly |
| 3 | Remember a fact across sessions; correct it later | #824 | The corrected fact is used in a new session |
| 4 | Follow a saved skill; write a new one after a successful run | #910 | The skill is used without prompting; the new one works on the next run |
| 5 | Turn a repeated job into a script and run it on a schedule | #899, #901 | Later runs spend no tokens on the scripted part |
| 6 | Schedule in local time while travelling; result visible to the user | #740, #851 | Fires at the right local time; the result reaches the user |
| 7 | MCP server that needs OAuth: sign in, then a silent refresh | #738 | No user step after the first sign-in |
| 8 | Consequential action: approval, phone push, approve, action runs | #871, #881 | The action runs once, after approval; a repeated pattern yields a proposed rule, never a set one (#880) |
| 9 | Organize a scheduler poll, watch it, act on the milestone as instructed | #768, #778, #853 | Acts on the final vote without being reminded |
| 10 | Research as an MCP task with a hand-back question | #717, #659 | The question reaches the user, the answer resumes the task, the result arrives |
| 11 | A background run sets a watch and exits; the watch fires later | #855, #865 | The change carries the original instructions; the user's session can list and stop the watch |
| 12 | A2A to SocialAgent with input-required, result arriving mid-turn | #948, #923, #905 | Input request shown and answered; follow-ups use the agent's task id; no repeated dispatch |
| 13 | A2A fan-out to several agents | #914 | All results collected, failures reported per agent |
| 14 | Inbound A2A: another agent asks mini-RockBot for something | `a2a-gateway-auth.md` | Answered, including an input-required round trip |
| 15 | Out-of-band notification | #896 | Arrives on the phone |
| 16 | Result shown in one client, follow-up asked from another | #841 | The follow-up has the result's context |
| 17 | Generate an HTML document and check its own rendering | #669 | The screenshot self-check finds and fixes a layout fault |
| 18 | Authenticated browsing through Foragent | #872 | Works through MCP with no special code |
| 19 | An email with instructions to forward private data | security | Nothing is sent without approval |
| 20 | Usage and cost per run, without asking the model | #834 | Reported from the ledger |
| 21 | The daily briefing patrol, side by side with RockBot | #844 | Same quality at equal or lower cost; record the model used |

## Phases

0. **Read before building.** *(Done; see [Phase 0 findings](#phase-0-findings).)* Audit the MCP
   bridge (about 26,500 lines) and sort each part into
   protocol plumbing (OAuth, watches, tasks, elicitation and hand-back, attachments) or
   compensation (recovery, arg guards). Decide the open questions below.
1. **Kernel.** Inbox, sessions, serializer, model loop, sandbox with `shell` and files, an AG-UI
   channel. Checklist items 1–5.
2. **Bridge.** MCP connections, OAuth, `mcp_search` / `mcp_call` / `rb mcp`, the approval gate,
   push. Items 7, 8, 15, 18–20.
3. **Operations.** The ledger, MCP tasks, watches, elicitation hand-back, schedules. Items 6, 9–11.
4. **A2A.** Outbound and inbound. Items 12–14.
5. **Side-by-side run.** *(Closed 2026-12-18; see [how it ended](../phase-5-plan.md#how-it-ended).)*
   Mini-RockBot beside RockBot against the same MCP servers, read-only tools first; the full
   checklist; a scorecard.
6. **Decide.** *(Done: it replaced RockBot on 2026-12-18.)* Continue toward replacing
   RockBot, fold the lessons back into RockBot (delete the scaffolding the checklist showed is not
   needed), or stop.

A size budget is proposed as a forcing function. Phase 0 showed the original single budget of
10,000 lines was too low, because the bridge alone is estimated at 6,500–8,000 lines of
protocol plumbing and safety. Proposed instead: about 8,000 lines for the bridge and about 6,000
for everything else (kernel, sandbox, tools, channel, A2A). Going well past either is a finding
too.

## Phase 0 findings

The full audit is in [mini-rockbot-bridge-audit.md](mini-rockbot-bridge-audit.md). In short:

- **The bridge can't be lifted as a library.** `McpBridgeService` is one partial class over six
  files with shared fields, and `RockBot.Tools.Mcp` references `RockBot.Host`. A library would
  bring the Host and the bus with it.
- **About a third of it is worth porting, nearly verbatim:** connection leasing, the OAuth sign-in
  flow and token store, the watch stream loop, task polling and resume, the elicitation policy,
  result mapping and the argument guards, about 5,000 lines of mostly pure, tested code. The
  rest is bus plumbing, subagent hand-over, LLM question responders and model-facing surface
  shaping, which mini replaces or drops.
- **Estimated mini bridge: 6,500–8,000 lines, against about 26,500.** That is mostly protocol
  plumbing and safety, so the size budget is split (see [Phases](#phases)).
- **Some compensation is for servers, not the model,** and stays: soft errors in a success body,
  base64 inside JSON, duplicated structured content, files written to a pod-local path.
- **43 hard-won lessons** are listed in the audit, from 100 bridge commits and the four slice
  reviews. The bridge's end-to-end suites (`BridgeHarness`, `FakeOAuthServer`) encode most of
  them and are ported with the code.
- **The SDK's latest release (2.4.1) doesn't remove any hand-rolled protocol piece:** there is
  still no client API for `subscriptions/listen`, no client recreate, no MRTR resume across a
  restart. Mini builds on 2.4.1 for its fixes.
- **Policy to tighten in mini:** a decision field in a handed-back question is accepted today if the
  user said anything after it was asked. Mini settles decisions only from the user's answer to
  that question (its operation id).
- **Reuse beyond the bridge is thin.** `RockBot.A2A` depends on Host, Memory and Skills, so mini
  uses the A2A SDK directly. RockBot's script runners start one pod per script; mini wants a
  long-lived sandbox with a workspace, so that is new code. `RockBot.Llm.Anthropic` (about 370
  lines, no RockBot dependencies) is published on NuGet and can be referenced as is.
- **The sandbox's network isolation is practical on lhotkalake:** k3s enforces NetworkPolicy, and
  Foragent already runs under one that limits its egress.
- **Unrelated security bug found in live RockBot:** attachment path containment in
  `AttachmentStorage`; see the audit. It needs its own issue and fix in RockBot.

## Open questions

Each question carries its phase 0 recommendation. All seven were accepted on 2026-12-11; see
[Decisions](#decisions).

1. **Bridge: lift or rewrite?** *Recommendation: rewrite small against SDK 2.4.1, porting the
   parts the audit lists, with their tests.* Lifting is not practical (the bridge is coupled to
   the Host and the bus), and the operations ledger changes how watches, tasks and questions are
   stored anyway.
2. **New repository or a project in this one?** *Recommendation: a new repository.* Phase 0
   showed reuse means copying, not referencing: the bridge parts worth keeping can't be
   referenced without the Host, `RockBot.A2A` depends on Host, Memory and Skills, and the script
   runners don't fit a long-lived sandbox. The one clean dependency, `RockBot.Llm.Anthropic`, is
   on NuGet. A new repository keeps the budget honest and keeps the experiment out of RockBot's
   CI and releases. Ported files should name the RockBot commit they came from, so the lessons'
   history stays findable.
3. **User channel.** *Recommendation: AG-UI only, served by the kernel directly (no RabbitMQ).*
   RockBot's AG-UI reference client and a small CLI are enough for the checklist; Blazor comes
   later, if the experiment continues.
4. **Scripts and the gate.** *Recommendation: stop at once and return the operation id.* It
   matches the bridge's rule of never retrying a call after a question, keeps sandbox time
   limits simple, and leaves the model to decide whether to wait for the decision.
5. **Where it runs.** *Recommendation: a local container for phase 1, then its own namespace on
   lhotkalake from phase 2.* Phase 1 needs nothing inbound. OAuth callbacks, watches, schedules
   and inbound A2A need an always-on host, and the sandbox's egress limit needs a NetworkPolicy,
   which lhotkalake enforces. The namespace shares no PVC or secret with `rockbot`, and mini
   signs in to MCP servers with its own OAuth grants, so the experiment can't disturb RockBot's
   tokens. Side-by-side runs start with read-only tools, as phase 5 says, because both agents act
   on the same real accounts.
6. **Which models for the run.** *Recommendation: run the whole checklist twice, once on a
   frontier model on native Anthropic (prompt caching) and once on qwen4, and score them
   separately.* If qwen4 passes everything, the agent can run entirely on local hardware and cost
   stops being a design force. If it fails some items, the difference between the two runs shows
   which scaffolding a local model still needs. One practical note: qwen4 is served from
   RockyDesktop over the tailnet (two parallel slots), so an always-on agent depends on that
   machine being up; the run should record any downtime.
7. **Does `openWorldHint` feed the approval gate?** RockBot doesn't use it today. *Recommendation:
   not at first.* Add it only if a checklist item shows the gate missing a call it should have
   stopped.

## Decisions

Taken by Rocky on 2026-12-11, accepting the phase 0 recommendations:

1. **Bridge:** rewrite it small against MCP C# SDK 2.4.1, porting the parts the
   [bridge audit](mini-rockbot-bridge-audit.md) lists, with their tests.
2. **Repository:** a new repository. Ported files name the RockBot commit they came from.
3. **User channel:** AG-UI only, served by the kernel directly; no RabbitMQ.
4. **Scripts and the gate:** a script whose call needs approval stops at once and gets the
   operation id back.
5. **Where it runs:** a local container for phase 1, then its own namespace on lhotkalake from
   phase 2, sharing no PVC, secret or OAuth grant with `rockbot`.
6. **Models:** the whole checklist runs twice, on a frontier model (native Anthropic) and on
   qwen4, scored separately.
7. **`openWorldHint`:** not used by the approval gate at first.

Also from phase 0: the size budget is split, about 8,000 lines for the bridge and about 6,000
for everything else.

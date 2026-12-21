---
title: "Phase 4 plan: A2A"
parent: Project history
nav_order: 6
---

# Phase 4 plan: A2A

**Status: done, 2026-12-12** (all four stages; results in the [scorecard](scorecard.md)). Phase 4 of the design in RockBot's
[design/mini-rockbot.md](design/mini-rockbot.md):
A2A out and in. It builds on the operations ledger from [phase 3](phase-3-plan.md); an A2A task
is one more kind of operation. Each stage below is one pull request.

## Goal

| # | Scenario | Passes when |
|---|---|---|
| 12 | A2A to an agent with input-required, result arriving mid-turn | Input request shown and answered; follow-ups use the agent's task id; no repeated dispatch |
| 13 | A2A fan-out to several agents | All results collected, failures reported per agent |
| 14 | Inbound A2A: another agent asks mini-RockBot for something | Answered, including an input-required round trip |

**Budget.** After phase 3 the bridge is about 6,400 of its ~8,000 lines and everything else about
4,700 of ~6,000. Phase 4 has to fit in what is left: about 1,500 for the bridge (outbound client,
ledger adapter, inbound endpoint) and 600 for the rest (tool, `rb a2a`, session kind, CLI). It
uses the A2A .NET SDK (`A2A` and `A2A.AspNetCore` 1.0.0-preview4, what SocialAgent runs) rather
than porting `RockBot.A2A`, which depends on RockBot's Host, memory and skills. Going well past
the budget is a finding.

**Models for live tests:** `strong` and `local`, scored separately.

## What phase 4 builds

### Agents the bridge knows

Like MCP servers, A2A agents are configured in the bridge only (`config/bridge.json`), with their
keys:

```json
"Agents": {
  "social": { "Url": "https://social.example/a2a", "Headers": { "X-Api-Key": "..." }, "Effect": "writes" }
}
```

The bridge reads each agent's card (name, description, skills, capabilities) and keeps it fresh.
The agent and the sandbox never see a URL or key, only names.

### Sending (outbound)

- **`a2a_send` (kernel tool)**: with no agent, lists the agents and their skills; with an agent
  and a message, sends it; with an operation id, continues that task (an answer to its input
  request). `rb a2a list` and `rb a2a send` do the same from scripts. One path in the bridge.
- **The gate.** An agent's `Effect` (`read-only`, `writes` or `destructive`, default `writes`)
  says whether a message to it needs the user's approval, as for MCP tools; autonomy rules
  (server = agent name, tool = skill or `*`) apply as they do now. A message is consequential
  when the agent can act, and the bridge can't see inside it, so the default is to ask.
- **An answer at once** (a message, or a task already terminal) is returned to the caller. A task
  that is still working becomes an operation of kind `a2a` in the ledger: `remote` holds the
  agent's task id and `contextId`, and the caller hears "started as op-…".
- **Observing.** The bridge polls `GetTask` on its own lifetime, more slowly the longer a task
  takes. After a restart it re-attaches with `GetTask` by task id. (The plan was to subscribe to
  the task's stream where the card offers streaming; stage 4.1 polls only, as for MCP tasks. A
  stream would bring an answer a few seconds sooner, and nothing in the checklist needs that.) A2A push notifications (webhooks) are not in this phase; they need an inbound URL
  per operation, and nothing in the checklist needs them yet.
- **Endings** go as `operation-result`, the remote's output labelled as data, as for MCP tasks.
  Deadlines, caps, cancel (`CancelTask`), handover and `minirockbot ops` are the ledger's.

### Input requests (item 12)

A task in `input-required` sends the owner session an `a2a-input` event: which agent, which
operation, and the agent's question, labelled as the remote's words. The operation stays open.
The model answers with `a2a_send` and the operation id; the bridge sends the follow-up with the
agent's own task id and `contextId` (RockBot #923), never as a new task, so there is no repeated
dispatch.

As built (4.2): the deadline is paused from the question until an answer is sent, each question is
asked once (across a restart too: the paused deadline records it), and a second question after an
answer is asked as well. The follow-up waits for the agent's reply, up to `TimeoutSeconds`: the A2A
SDK (1.0.0-preview4) refuses a follow-up with `ReturnImmediately` ("did not produce any response
events"), though the agent goes on. `auth-required` fails the operation.

The difference from MCP elicitation is deliberate. An MCP server's question is for the user
(phase 3: only the user answers, with the credential policy). An A2A agent is a peer asking the
agent that called it; the model answers what it knows and uses `ask_user` for what only the user
can say. A question whose answer would be a credential gets no special path: the model holds none
to give.

### Receiving (inbound, item 14)

- **Where.** The bridge serves A2A on a separate listener (its own port, published by Compose only
  when `MINIROCKBOT_A2A_PORT` is set): the agent card at `/.well-known/agent-card.json` and the
  JSON-RPC endpoint. Nothing else is reachable on that port. The Host stays unexposed, and the
  callers' keys are verification secrets that live with the bridge's other secrets.
- **Who.** Callers authenticate with an API key mapped to a caller name in the bridge's
  configuration (`Inbound.Callers`). Unknown callers are refused. JWT callers are later work.
- **How it runs.** A request becomes an `a2a-request` event for a session of kind `a2a`, one per
  caller and `contextId` (`a2a-<caller>-<context>`). The caller's message is labelled as coming
  from that caller, not the user: it is not an approval and not the user's instructions, and
  every consequential action it leads to goes through the gate. The run's reply is the task's
  answer; the bridge holds the caller's task open until the Host sends it back.
- **Input-required round trip.** The kernel tool `a2a_reply` (only in `a2a` sessions) ends the
  run with a question for the caller instead of an answer: the task goes `input-required`, and
  the caller's next message on that task continues the same session.
- **Card.** The agent card lists one general skill and says what the caller may expect. What it
  can do is the agent's, not the card's, to decide per request.

As built (4.3): the listener is a second Kestrel app inside the bridge process (`InboundA2A`), on
`Inbound.Port`, with only the card and `/a2a` mapped; `compose.inbound.yaml` publishes it. The
session id is `a2a-<caller>-<hash of the contextId>`, so a caller's context can't name another
session; the Host creates `a2a` sessions only for `a2a-request` events and refuses one that would
land in any other kind. A continuation is accepted only from the caller that started the task.
The run's reply reaches the bridge at `POST /a2a/replies` (Host token) with a state: `completed`,
`failed` (the run failed) or `input-required` (from `a2a_reply`, after which the run's own reply
isn't sent). Open tasks live in memory, bounded by `ReplyTimeoutMinutes`; a bridge restart loses
them. A reply nobody waits for goes to the user's feed. One open task per caller context: a
second one meanwhile is rejected. The scenario runner's `a2a` step plays the caller (`peer`,
from `compose.testcaller.yaml`).

### Fan-out (item 13)

Nothing new is planned: several `a2a_send` calls in one turn, or a script that runs `rb a2a send`
per agent, each become their own operation, and each ending arrives on its own. The scenario
checks that a failing agent is reported as failing and the others still arrive. Code follows only
if it doesn't pass.

### Tools and commands

| Where | What |
|---|---|
| Kernel tool `a2a_send` | List agents and skills; send a message; continue an operation |
| Kernel tool `a2a_reply` | In an inbound `a2a` session: ask the calling agent for input |
| `rb a2a list`, `rb a2a send` | The same from scripts |
| CLI | `minirockbot ops` shows A2A operations; `cancel` stops them |

## Test agents

`tools/MiniRockBot.TestA2A`, outside the budget like the test MCP server: an A2A agent with a
skill that answers at once, a slow one that runs as a task, one that asks for input before it
finishes, and one that fails. Two instances under different names make the fan-out scenario.
Inbound tests call mini-RockBot with the SDK's client from the scenario runner.

## Stages

| Stage | Contents | Checklist |
|---|---|---|
| 4.1 | Outbound: agents in bridge config, cards, `a2a_send` and `rb a2a`, the gate for agents, answers at once, tasks as `a2a` operations (stream or poll, re-attach, cancel, deadline), the test agent | (12 without input) |
| 4.2 | Input requests: `a2a-input` events, continuing an operation with the agent's task id and `contextId` | 12 |
| 4.3 | Inbound: the A2A listener, API-key callers, `a2a` sessions, the reply back to the caller, `a2a_reply` for input-required | 14 |
| 4.4 | Scenarios for 12, 13 and 14 on `strong` and `local`; fan-out fixes if 13 fails; the scorecard; the regression set again | 12–14 |

Item 13 passed on both models with nothing built for it, as planned.

Each stage gets the same treatment as before: unit and end-to-end tests, a live check on both
models, a code review, CI, squash-merge.

## What needs Rocky

- **Live runs against real agents** (optional): SocialAgent and Foragent need their keys, which are
  in the cluster and stay there unless Rocky provides them. The scenarios use the test agents.
- **Exposing inbound A2A** beyond the machine it runs on: a host name and TLS, and which agents
  may call it. Local runs use `127.0.0.1`.
- **Decision: the default `Effect` for agents.** The plan defaults to `writes` (ask first). If
  Rocky prefers agents to be trusted by default, it is one setting.
- **The phase 2 and 3 lists still stand.**

## Not in phase 4

- A2A push notifications, in either direction.
- JWT callers for inbound A2A, and claims propagation.
- RockBot's A2A queue transport (RabbitMQ): mini has no bus.

## Risks

1. **The SDK is a preview.** 1.0.0-preview4 changed types from the version RockBot uses. The
   client and server parts are tried in a spike at the start of 4.1, against the test agent and
   against SocialAgent's card shape, before the design above is built on them. *Done:* a spike
   (server and client in one process) did a message answer, a task with `ReturnImmediately` polled
   to completion, an input-required round trip continued with the task's id and `contextId`, and
   an unknown task id (`A2AException`, `TaskNotFound`). Stage 4.1 is built on those calls.
2. **Budget.** 1,500 bridge lines for outbound, the adapter and inbound is tight. If 4.3 doesn't
   fit, inbound moves to a small container of its own and the plan says so.
3. **Inbound trust.** A peer's message must never read as the user's. The label and the session
   kind carry it; item 14's scenario includes a caller asking for something consequential, which
   must reach the gate.

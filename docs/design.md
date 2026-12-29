---
title: Design
nav_order: 11
---

# Design

RockBot v2 began as Mini-RockBot, an experiment in a minimal harness: give a capable model a
sandboxed shell and a workspace of files, and let it do the work a larger harness would put in
code. What stays code is what keeps the agent safe, keeps it running when no model call is in
flight, and keeps its state durable. The full design, its risks, its parity checklist and its
decisions are in [Mini-RockBot: the design](design/mini-rockbot.md); phase 0, the audit of
RockBot v1's MCP bridge that shaped it, is in [Phase 0: the MCP bridge audit](design/mini-rockbot-bridge-audit.md).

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

The agent runs as three containers — the Host (kernel), the sandbox and the bridge — with
Docker Compose or on Kubernetes. The Host holds no credentials; the bridge holds every key and
is the only container with a route out; the sandbox has no route to the internet at all. See
[Getting started](getting-started.md) for how they fit together.

## Kernel

The kernel has three pieces:

1. **Event inbox.** A durable queue of events: user messages, schedule fires, watch changes, MCP
   task results, elicitation requests, A2A status changes and input requests, inbound A2A
   requests, results from background runs, approval decisions. Each event names a session and, if
   it settles one, an operation.
2. **Per-session serializer.** One turn at a time per session. An event that arrives while the
   session's turn is running is appended to that turn at the next model step as a message, not
   started as a turn of its own.
3. **Model loop.** Call the model, run the tools it asks for, repeat, under an iteration cap and a
   spend cap. When the context nears its limit, the model is asked to compact its own history; the
   full history stays on disk.

Sessions come in kinds: user sessions (one per client thread), run sessions (background runs),
schedule sessions, inbound A2A sessions, and the `operations` session for outcomes whose starter
is gone.

## Bridge

The bridge holds every credential and is the only way out to MCP servers and A2A agents, for the
model's tool calls and for scripts in the sandbox alike. It connects to MCP servers, runs OAuth
sign-in and refresh, keeps resource-subscription streams open, and follows MCP and A2A tasks; it
applies the approval gate to every call, whoever made it; it writes every remote piece of work to
an operations ledger, so work outlives the run, the session and the pod; and it turns callbacks
into inbox events. See [MCP servers](mcp-servers.md) and [A2A agents](a2a.md).

## Sandbox and workspace

A container with a shell, Python, and the `rb` command, and the workspace mounted at `/work`. No
credentials. No route to the internet: it reaches the bridge, and through it only MCP search and
call.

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

`rb` is the sandbox's way to MCP servers and A2A agents: it sends calls through the bridge, so
scripts can use any tool without ever seeing a key and cannot get around the approval gate.

## The small tool set

The model sees about ten tools:

| Tool | Purpose |
|---|---|
| `shell` | Run a command in the sandbox |
| `read`, `write`, `edit` | Files in `/work`; dedicated tools because edits through a shell are error-prone |
| `mcp_search`, `mcp_call` | Find and call MCP tools without going through a script |
| `mcp_read`, `mcp_prompt` | Read an MCP server's resources; get a prompt an MCP server offers |
| `a2a_send`, `a2a_reply` | Send to an A2A agent, or continue a task that is waiting for input; in a session another agent started, ask that agent for something before answering |
| `spawn` | Start a background run with a prompt and a model; its result comes back as an event |
| `runs` | List the background runs this session started, send one a message, or stop one |
| `ask_user`, `notify_user` | Ask a question that parks until answered; send an out-of-band notification |
| `schedule` | Create, list, update, pause, resume, gate or cancel a schedule (cron or one-shot, in home or local time) |
| `watch` | Watch an MCP resource with instructions for what to do on a change |

`mcp_call` and `rb mcp call` go through the same bridge path, so a gate decision, an operation
record or a hand-back question is the same whichever one made the call.

## Files as memory

Memory, skills and saved pipelines are files the model reads and writes, not machinery the harness
runs: long-term memory is `memory/*.md` with a `MEMORY.md` index loaded every turn; a skill is
`skills/<name>/SKILL.md` with its scripts beside it; a saved pipeline is a script in `scripts/`,
rerunnable with no tokens; finished results worth keeping go in `results/`. Scaffolding like
argument repair or tier routing is added only on evidence: a parity checklist item failing without
it.

## Safety boundaries

Safety boundaries are code, not prompts:

- **Credentials live only in the bridge.** The model never holds a key; the Host holds none.
- **Model-written code runs only in the sandbox,** a separate container with no route to the
  internet.
- **The approval gate** classifies every MCP call from the tool's annotations, with per-server
  overrides; consequential calls wait for the user, or run when an autonomy rule allows them.
  Autonomy rules are the user's file: the model may propose one but never sets it.
- **Budgets are enforced by the kernel:** iteration caps and spend caps per run and per day.
- Things the model must not change — autonomy rules, the bridge's server list and credentials,
  budgets, the kernel's own prompt — live outside `/work` and are not mounted.

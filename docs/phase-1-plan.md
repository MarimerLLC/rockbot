---
title: "Phase 1 plan: the kernel"
parent: Project history
nav_order: 3
---

# Phase 1 plan: the kernel

**Status: plan, 2026-12-11.** Phase 1 of the design in RockBot's
[design/mini-rockbot.md](design/mini-rockbot.md).
Each stage below is one pull request.

## Goal

A kernel that passes parity checklist items 1–5 on both a frontier model and qwen4, with no MCP or
A2A yet (those are phases 2–4):

| # | Scenario | Passes when |
|---|---|---|
| 1 | Multi-turn chat with tool use, across a kernel restart | The conversation continues after the restart with no lost turn |
| 2 | Long session past the context window; ask about an early detail | The detail is recalled correctly |
| 3 | Remember a fact across sessions; correct it later | The corrected fact is used in a new session |
| 4 | Follow a saved skill; write a new one after a successful run | The skill is used without prompting; the new one works on the next run |
| 5 | Turn a repeated job into a script and run it on a schedule | Later runs spend no tokens on the scripted part |

Budget: phase 1 code counts against the ~6,000-line "everything else" budget, and should use well
under half of it, since phases 3 and 4 add the operations ledger and A2A.

## What phase 1 builds

```
 CLI / AG-UI client ──HTTP──▶ Host (ASP.NET) ──▶ Kernel ──▶ model (Anthropic | OpenAI-compatible)
                                                  │
                                                  ├── SQLite: sessions, messages, inbox, schedules, usage
                                                  └──HTTP──▶ Sandbox container: shell + /work
```

### Projects

| Project | What it holds |
|---|---|
| `src/MiniRockBot.Kernel` | Inbox, sessions, serializer, model loop, prompt assembly, tools, schedules, compaction, caps. No ASP.NET dependency |
| `src/MiniRockBot.Host` | ASP.NET app: configuration, model clients, the AG-UI endpoint, hosted services |
| `src/MiniRockBot.Sandbox` | Small HTTP server that runs **inside** the sandbox container: exec and file operations on `/work` |
| `src/MiniRockBot.Cli` | Spectre.Console chat client over AG-UI |
| `tests/MiniRockBot.Kernel.Tests` | Unit and integration tests with a scripted fake model |
| `tests/MiniRockBot.Sandbox.Tests` | Sandbox tests (Docker-backed ones are inconclusive without Docker) |

### Storage: SQLite

One database file, owned by the kernel, through `Microsoft.Data.Sqlite`. SQLite rather than JSON
files because the inbox, schedules and (in phase 3) the operations ledger need transactions: the
phase 0 watches audit found "record the change, then enqueue its turn" should be one atomic step.

| Table | Holds |
|---|---|
| `sessions` | id, kind (`user`, `run`, `schedule`), parent id, model alias, created |
| `messages` | session id, sequence, role, content (JSON of `ChatMessage`), compacted flag, created |
| `inbox` | id, session id, kind, payload (JSON), state (`pending`, `delivered`), created, delivered |
| `schedules` | id, cron or one-shot time, time zone, prompt, model alias, next fire, enabled |
| `usage` | run id, session id, model, input / output / cache tokens, cost, time |

Every message is also appended to `sessions/<session>.jsonl` in the workspace, so the full history
is greppable by the model after compaction (the cheap structural cue from RockBot #530).

### Sandbox

A long-lived container, not a pod per command. It runs `MiniRockBot.Sandbox`, a minimal HTTP
API, as a non-root user, with the workspace mounted at `/work`. The image has bash, Python 3,
git, curl and common CLI tools.

- `POST /exec` `{command, cwd, timeoutSeconds}` → `{exitCode, stdout, stderr, truncated}`.
  Output over ~30,000 characters is cut to head and tail, and the full output is written to
  `/work/.out/<id>.txt` with the path in the result.
- `GET /files?path=&offset=&limit=`, `PUT /files?path=` for the `read` and `write` tools. `edit`
  is read, exact replace, write, done by the kernel.
- Every path is resolved inside `/work`, with no symbolic links followed (RockBot #956).
- The kernel authenticates with a bearer token generated at startup and passed to the container
  as an environment variable. The sandbox holds no other secret.

Phase 1 runs it locally with Docker (decision 5): one container, `/work` bind-mounted from a
host data directory, the API port published on `127.0.0.1` only. **In phase 1 the sandbox has
outbound network access.** It holds no credentials, so that exposes no key, but it is not the
final shape: egress is limited to the bridge in phase 2, under a NetworkPolicy on lhotkalake.

The kernel reaches the workspace only through this API, including for prompt assembly, so it
works the same when kernel and sandbox are in different pods.

### Workspace layout

As in the design:

```
/work
  AGENTS.md            standing instructions the model maintains (loaded every turn)
  memory/MEMORY.md     index loaded every turn; one fact per file beside it
  skills/<name>/SKILL.md (front matter: name, description), plus scripts and assets
  scripts/             saved, rerunnable scripts
  results/             finished results worth keeping
  sessions/            per-session history (JSONL), written by the kernel
  .out/                full output of long commands
```

Phase 1 leaves `sessions/` writable by the sandbox; a read-only mount comes with the cluster
deployment in phase 2.

### Tools (phase 1)

| Tool | Notes |
|---|---|
| `shell` | `command`, optional `cwd`, `timeout_seconds` (default 120, max 600) |
| `read` | `path`, optional `offset`, `limit` (lines); numbered lines |
| `write` | `path`, `content` |
| `edit` | `path`, `old_text`, `new_text`; `old_text` must occur exactly once |
| `spawn` | `prompt`, optional `model`; starts a background run whose result returns as an event |
| `schedule` | `action` (`create`, `list`, `cancel`), cron or `at`, `time_zone`, `prompt`, optional `model` |

The MCP, A2A, `ask_user`, `notify_user` and `watch` tools arrive in later phases. Tool
descriptions are short and factual; no usage nudges.

### Prompt assembly

Per model call, in a stable order so the prefix caches:

1. The kernel's base prompt (`src/MiniRockBot.Kernel/Prompts/base.md`): who the agent is, the
   workspace layout, how memory and skills work as files, that saved scripts are the way to
   make a repeated job cheap. Short, and not editable by the model.
2. `AGENTS.md`.
3. `memory/MEMORY.md`.
4. The skills index: one line per skill from its front matter.
5. Per call, after the cached prefix: current time (home and local zone), session kind, and the
   structural cue when earlier messages were compacted.

Items 2–4 are read fresh for every model call, so a change to `AGENTS.md` or the memory index
in the middle of a turn shows at the next step. The cost: that change also invalidates the
prompt cache for the whole conversation once. Stage 1.5's usage numbers show whether loading
them once per run would be worth the staleness.

### Model loop

One loop the kernel owns, not `FunctionInvokingChatClient`, because between model steps it must
also drain the inbox and enforce caps.

1. Build the prompt and messages; call the model with streaming; forward text deltas to the
   session's listeners.
2. If the response has tool calls, run them (in parallel when there are several), append the
   results.
3. **Drain pending inbox events for this session** and append them as one user-role message
   (events that arrive mid-turn join the running turn; this avoids RockBot's #905 race by
   construction).
4. Check the caps; repeat until a response has no tool calls.

Caps, enforced by the kernel and set in configuration: iterations per run (default 50), tokens
per run, and spend per day (from a price table in configuration). Hitting a cap ends the run
with a plain statement of which cap.

Compaction: when the estimated prompt passes a threshold (default 60% of the model's context
window), the kernel asks the same model to summarize the messages before the last few turns,
stores the summary as a message, and marks the older messages compacted. They stay in SQLite
and in `sessions/<id>.jsonl`.

### Inbox and serializer

- Every input is an inbox row: a user message, a schedule fire, a background run's result.
- One worker per session; at most one turn per session at a time.
- An event for an idle session starts a turn. An event for a busy session waits for the next
  model step of the running turn (step 3 above).
- On startup, pending rows are processed again. A row is marked delivered in the same
  transaction that appends it to the session's messages.

### Sessions and background runs

- `user` sessions: one per client thread.
- `run` sessions: started by `spawn`, with a parent. Their final reply becomes an inbox event in
  the parent session. (When a run ends with open operations, they pass to the parent; that rule
  arrives with the ledger in phase 3.)
- `schedule` sessions: one per schedule, persistent across fires and compacted like any other.
  The final reply of a fire is published on the notification channel (below).

### Models

Configured as named aliases (decision 6):

- `strong`: native Anthropic through `RockBot.Llm.Anthropic` (NuGet), which adds prompt caching.
- `local`: qwen4 through `Microsoft.Extensions.AI.OpenAI` against an OpenAI-compatible endpoint.

Endpoints and keys come from user-secrets or environment variables, never from the repository.
A session's model is set when it is created (CLI flag, `spawn` argument, or schedule).

### User channel: AG-UI

Served by the Host directly (decision 3), with event types from `AGUI.Abstractions`:

- `POST /agui`: a run on a thread (`threadId` = session). The response is the run's SSE stream:
  `RUN_STARTED`, `TEXT_MESSAGE_*`, `TOOL_CALL_*`, `RUN_FINISHED`/`RUN_ERROR`. A POST to a thread
  whose turn is running adds the message to that turn and streams the rest of it.
- `GET /agui/notify`: an SSE stream of output not tied to a client's run (background results,
  schedule fires), with `Last-Event-ID` replay from SQLite.
- `GET /agui/threads/{id}/messages`: history.

Authentication in phase 1: a single bearer token from configuration, and the Host listens on
localhost only. Real authentication arrives with the cluster deployment.

The CLI (`MiniRockBot.Cli`) is a chat REPL over these endpoints, with a one-shot mode
(`-p "prompt"`) and a JSONL output mode for scripted scenario runs.

## Stages

| Stage | Pull request | Checklist |
|---|---|---|
| 1.1 | Solution skeleton, SQLite store, model clients, the model loop with no tools, AG-UI `POST /agui`, CLI. Chat works and survives a restart | 1 (without tools) |
| 1.2 | Sandbox server and image, Docker launcher, `shell`/`read`/`write`/`edit`, workspace layout, prompt assembly | 1, 3, 4 |
| 1.3 | Inbox and serializer, mid-turn events, caps, usage, compaction, JSONL history | 2 |
| 1.4 | `spawn`, schedules, `/agui/notify` | 5 |
| 1.5 | Scenario runner and the checklist items 1–5 on both models; scorecard in `docs/` | 1–5 |

Each stage has unit tests with a scripted fake model (`IChatClient` returning canned responses
and tool calls), so the kernel's behavior is tested without a real model. Stage 1.5 is the only
one that calls real models.

## Not in phase 1

MCP, A2A, the bridge, the approval gate, `ask_user`/`notify_user`, watches, the operations
ledger, the cluster deployment, Blazor. The sandbox's network restriction comes in phase 2.

## Risks for this phase

- **Docker on Windows.** The sandbox tests need Docker; on a machine without it they report
  inconclusive, and CI (Ubuntu) runs them.
- **qwen4 tool calling over the OpenAI-compatible API.** If its tool-call format needs
  adaptation, that is the first evidence for or against "no compensation"; record it in the
  scorecard rather than patching around it silently.
- **Compaction quality** decides item 2. If self-summarized history loses details, the JSONL cue
  should still let the model find them with `grep`; the scorecard shows which happened.

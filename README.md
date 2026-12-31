# RockBot

An autonomous, cloud-native personal agent.

<img width="153" height="153" alt="RockBot logo" src="docs/assets/images/rockbot-s.png" />

---

## What is RockBot?

RockBot is a personal AI agent that works for you around the clock: it chats with you, reads
and acts on your email, calendar, files and other services through MCP servers, works with
other agents over A2A, runs scheduled tasks, watches for changes, and asks before it does
anything that matters.

It is built so that a capable model can do real work without being trusted with your secrets:

- **The model never holds a credential.** A bridge holds every key (model providers, MCP
  servers, OAuth tokens) and is the only way out to MCP servers and A2A agents.
- **Model-written code runs only in a sandbox,** a separate container with a workspace of files
  and no network of its own.
- **MCP and A2A are the integration surfaces,** in both directions, including callbacks:
  resource watches, long-running tasks and questions for the user.
- **Safety boundaries are code, not prompts:** the approval gate, budgets and the sandbox.

The agent itself is small: a kernel (durable inbox, a serializer per session, one model loop), a
sandboxed shell, and about ten tools. Memory, skills and saved pipelines are files the model
reads and writes. It runs as a handful of containers with Docker Compose or on Kubernetes, and
works with frontier models (Anthropic) and self-hosted ones (any OpenAI-compatible endpoint).

You can get an overview via this [RockBot web presentation](https://marimerllc.github.io/rockbot-presentation/).

### RockBot v2

This is RockBot v2. It began as Mini-RockBot, an experiment in whether an agent could be **at
least as capable as RockBot v1**, keep its principles, and be far smaller by letting a capable
model do the work v1's scaffolding did. It was developed in
[MarimerLLC/mini-rockbot](https://github.com/MarimerLLC/mini-rockbot) (now archived) and replaced
v1 on `main`.

**RockBot v1**, the event-driven agent framework on a RabbitMQ message bus, lives on the
[`rockbot-v1`](https://github.com/MarimerLLC/rockbot/tree/rockbot-v1) branch (tag `v1-final`).
Its NuGet packages (`RockBot.*`) are released from that branch, and its documentation is in
that branch's [`docs/`](https://github.com/MarimerLLC/rockbot/tree/rockbot-v1/docs) folder. The
[rockbot.dev](https://rockbot.dev) site documents v2 and is built from `docs/` on `main`.

## Community

* [Discord server](https://discord.gg/eQjxWG6KYN)

## RockBot ecosystem

RockBot is one part of a family of projects that work together. Each runs as its own service, and
each holds only the secrets it needs.

### In this repo

| Project | What it is |
|---|---|
| [`RockBot.Host`](src/RockBot.Host) and [`RockBot.Kernel`](src/RockBot.Kernel) | The agent: AG-UI channel, sessions, the model loop, schedules, spawned runs and the notification feed |
| [`RockBot.Bridge`](src/RockBot.Bridge) | Holds every credential: model passthrough, MCP and A2A connections (out and in), OAuth sign-in, the approval gate, operations, watches and push |
| [`RockBot.Sandbox`](src/RockBot.Sandbox) | The container where model-written commands run, with the workspace and the `rb` helper |
| [`RockBot.Web`](servers/RockBot.Web) | MCP server for anonymous web search and fetch, with a headless browser |
| [`RockBot.Cli`](src/RockBot.Cli) | The `rockbot` command line: chat, notifications, approvals, operations and sign-in |

### RockBot v1 agents and MCP servers (on the `rockbot-v1` branch)

| Project | What it is |
|---|---|
| [`RockBot.ResearchAgent`](https://github.com/MarimerLLC/rockbot/tree/rockbot-v1/src/RockBot.ResearchAgent) | Research agent served as an MCP server with one `research` tool: scoped, multi-source research with a source log |
| [`RockBot.AdvisorCouncil`](https://github.com/MarimerLLC/rockbot/tree/rockbot-v1/src/RockBot.AdvisorCouncil) | Advisor council served as an MCP server with one `advise` tool: several advisor personas deliberate on a decision |
| [`McpServer.TodoApp`](https://github.com/MarimerLLC/rockbot/tree/rockbot-v1/src/McpServer.TodoApp) | Persistent to-do list with due dates and recurrence |
| [`McpServer.OpenRouter`](https://github.com/MarimerLLC/rockbot/tree/rockbot-v1/src/McpServer.OpenRouter) | Read-only OpenRouter account, credit, model and usage data |

### Related projects

| Project | What it is |
|---|---|
| [Adjutant](https://github.com/MarimerLLC/adjutant) | MCP server for email, calendar and contacts across multiple accounts: Microsoft 365, Outlook.com, Google Workspace, IMAP/SMTP, iCalendar feeds and JSON sources |
| [Scheduler](https://github.com/MarimerLLC/scheduler) | Finds a meeting time across people and organizations without anyone sharing their calendar; an MCP server, web UI and email, where everyone votes on the organizer's proposed times |
| [onedrive-mcp](https://github.com/MarimerLLC/onedrive-mcp) | MCP server for OneDrive across several Microsoft accounts (work/school and personal): browse, search, read, upload and share, with file bytes passed over MCP and HTTP instead of a shared disk |
| [Foragent](https://github.com/MarimerLLC/foragent) | Browser agent for signed-in, interactive web tasks, with credentials kept on its side |
| [MCP Aggregator](https://github.com/MarimerLLC/mcp-aggregator) | Gateway that puts many MCP servers behind one endpoint, with lazy loading, dynamic registration and both MCP and REST interfaces |
| [AgentRegistry](https://github.com/MarimerLLC/agentregistry) | Protocol-agnostic registry where agents (A2A, MCP, ACP) register and find each other, over HTTP or queues, including ephemeral agents |

## Design

The design and its decisions, written before the work started:

- [design/mini-rockbot.md](docs/design/mini-rockbot.md):
  the proposal, architecture, risks, parity checklist and decisions
- [design/mini-rockbot-bridge-audit.md](docs/design/mini-rockbot-bridge-audit.md):
  phase 0, the MCP bridge audit

This repository's own plans are in [docs/](docs/).

## Running it

RockBot runs as three containers with Docker Compose:

| Container | Holds | Network |
|---|---|---|
| `host` | The agent: kernel, model loop, AG-UI channel. **No credentials**, no Docker access | Reaches the bridge and the sandbox; its port is published on 127.0.0.1 for your clients |
| `sandbox` | The model's shell and the workspace (`/work`). No credentials | Internal only: no route to the internet |
| `bridge` | **Every key**: model provider keys, MCP server keys and OAuth tokens | The only container with a route out |

The Host reaches the model provider through the bridge, which adds the key, so a bug in the agent
cannot leak one. Only random tokens, scoped to each pair of containers, cross between them.

```bash
scripts/init-env.sh              # writes .env with fresh tokens (Git Bash on Windows)
# edit .env: set ANTHROPIC_API_KEY, or LOCAL_MODEL_ENDPOINT for an OpenAI-compatible server
docker compose up -d --build
```

Then chat with the CLI (`src/RockBot.Cli`), using `ROCKBOT_ACCESS_TOKEN` from `.env`:

```bash
export ROCKBOT_TOKEN="<ROCKBOT_ACCESS_TOKEN from .env>"
dotnet run --project src/RockBot.Cli -- --thread demo                    # REPL
dotnet run --project src/RockBot.Cli -- --thread demo -p "Hello"         # one message
dotnet run --project src/RockBot.Cli -- --thread demo -p "Summarize" --attach report.pdf
dotnet run --project src/RockBot.Cli -- listen                           # notifications
dotnet run --project src/RockBot.Cli -- stop demo                        # stop demo's run
```

Or open the web UI (`http://127.0.0.1:5290/`, the `ui` service with Compose). It is a Blazor
Server app (`ui/RockBot.Ui`, with v1's look) that holds the Host's token itself, so the browser
never sees it, and asks for no sign-in unless you turn on `Auth__*`. It chats (with the tool
calls shown), lists conversations (schedule and agent sessions read-only), follows the
notification feed, and handles approvals, operations and questions, MCP servers and their
sign-ins, schedules and usage. Its Files panel browses the workspace and downloads files, such
as Word documents and PDFs the agent made: the sandbox has pandoc, LibreOffice and Python
libraries for Word, Excel, PowerPoint and PDF baked in, since it has no internet to install them. The Host itself
serves no page.

Both clients can also hand files to the agent: the web UI's attach button and the CLI's
`--attach` upload files with `POST /workspace/uploads` (multipart, 50 MiB per file) and list
their workspace paths in the message's `attachments` forwardedProp, where the agent reads
them with its normal tools.

`--output jsonl` prints the raw AG-UI events, one per line. The workspace and the agent's data
are Docker volumes (`rockbot_workspace`, `rockbot_host-data`); set
`ROCKBOT_WORKSPACE` in `.env` to a directory to keep the workspace where you can read and
edit it. On Linux that directory must be writable by the containers' user (uid 1654), for
example with `chown 1654 <dir>`.

### Models, retries and fallbacks

Each model is an alias. The Host's `Models:<alias>` section says what it is: provider,
model id, context window and prices. The bridge's `Bridge:Models:<alias>` section says where
it is and which key it uses. A session, a schedule or `spawn` picks an alias. When a model
call fails, the kernel does the following:

- **A transient error** (a 5xx, Anthropic's 529 overload, a timeout, or a bridge that can't
  reach the server) is tried again on the same model: `Kernel:ModelRetries` more times (2),
  after `Kernel:ModelRetryDelaySeconds` (2, doubling) or the provider's `retry-after`.
- **A rate limit** (429) pauses that model for the provider's `retry-after` (30 s when it
  sends none, at most `Kernel:MaxRetryAfterSeconds`). The run moves straight to the next
  model. It waits only when there is no other model to move to.
- **Out of credit or quota** and **a refused key or model id** (401, 403, 404) hold the model
  out for `Kernel:ModelCooldownMinutes` (5).
- **A content filter** block moves on for that call only.
- **Anything else**, such as a prompt that is too long, fails the run, since every model would
  fail it the same way.

Pauses and cooldowns are shared by every session. The SDKs don't retry on their own. A
stream that fails part-way is tried again, and only a complete answer is stored.

`Fallbacks` lists, in order, the aliases that answer when a model can't. Each fallback is a
full alias of its own, in both the Host and the bridge. This is the chain RockBot v1 used for
its Balanced tier:

```jsonc
// Host (appsettings or Models__* environment variables; no keys)
"Models": {
  "strong": { "Provider": "Anthropic", "ModelId": "claude-sonnet-5-6", "Fallbacks": ["strong-openrouter", "terra"], ... },
  "strong-openrouter": { "Provider": "Anthropic", "ModelId": "anthropic/claude-sonnet-5.6", ... },
  "terra": { "Provider": "OpenAICompatible", "ModelId": "gpt-5.6-terra", "Images": true, "Pdfs": true, ... }
}
// Bridge (keys live only here)
"Bridge": { "Models": {
  "strong": { "Provider": "Anthropic", "ApiKey": "..." },
  "strong-openrouter": { "Provider": "Anthropic", "Endpoint": "https://openrouter.ai/api", "ApiKey": "..." },
  "terra": { "Provider": "OpenAICompatible", "Endpoint": "https://<resource>.cognitiveservices.azure.com/openai/v1", "ApiKey": "..." }
} }
```

OpenRouter's Messages API keeps Anthropic prompt caching. The bridge sends it the key as a
bearer token, which is what OpenRouter expects. A fallback's own `Fallbacks` are not
followed. The kernel skips a fallback when the daily spend cap stops it (caps apply to the
model that actually runs), when its context window can't hold the prompt, or when it can't
be shown a file the first model was shown. Each call's usage is recorded under the name of the model that
answered, along with the model it stood in for. `rockbot usage` and the web UI's usage
tab show those calls and what they cost. A run's outcome, and the `rockbot.model_fallback`
AG-UI event, say when a fallback answered.

### Background runs

A background run (`spawn`) or a schedule fire gets its own session. A run that finds no slot
free is queued and starts when one frees — a schedule fire is never refused, it just waits.
In the Host's `Kernel` settings:

- `Kernel:MaxConcurrentBackgroundRuns` (3; 0 or less: no limit): background turns running at once.
- `Kernel:MaxConcurrentRunsPerModel` (none; e.g. `{ "local": 2 }`): an extra cap for one model alias.
- `Kernel:MaxWaitingBackgroundRuns` (10; 0 or less: no limit): turns waiting before `spawn` refuses.

The session that started a run can keep controlling it: the `runs` tool lists the runs that session
started and what each is doing, sends one a message — more instructions, or a follow-up question
after it finished — and stops one, with every run below it. A stop is noted in the run's history.
When the user made it, the session that started the run hears of it. The user can do the same with
every run, whoever started it, in the web UI's Operations panel or with `rockbot runs`, `run send`
and `run stop`. The outcome still goes to the session that started the run.

### MCP servers

The agent reaches MCP servers only through the bridge, with the `mcp_search` and `mcp_call`
tools; it never sees a server's URL or key. List your servers in `config/bridge.json` (copy
`config/bridge.example.json`; the file is ignored by Git and mounted into the bridge only):

```json
{
  "Bridge": {
    "Servers": {
      "mail": {
        "Url": "https://mail-mcp.example.com/mcp",
        "Headers": { "X-Api-Key": "the server's key" },
        "DeniedTools": [ "delete_message" ]
      }
    }
  }
}
```

Each server takes `Url`, `TransportMode` (`auto`, `sse` or `streamable-http`), `Headers`,
`AllowedTools`, `DeniedTools` and `TimeoutSeconds` (default 60). The bridge picks up changes to
the file without a restart, retries servers that are down every minute, and notices when a
server's tools change.

Scripts the agent writes reach the same servers from the sandbox with `rb`:

```bash
rb mcp search "unread mail"
rb mcp call mail read_inbox '{"limit": 5}'    # files it returns are saved under inbox/
```

`rb` holds no server key either: the sandbox has a token of its own
(`ROCKBOT_BRIDGE_SANDBOX_TOKEN`), which the bridge accepts for MCP search and call only.
Calls are attributed to the session and run whose `shell` command started the script. A `.env`
made before `rb` existed lacks that token; add it with any random value (`openssl rand -hex 32`).

#### The web: search and read pages

The agent has no route to the internet of its own. `servers/RockBot.Web` is an MCP server
for that: `web_search` (Brave Search) and `web_fetch`, which returns a whole page as Markdown
(text files as they are, PDFs and images as files), reads GitHub issues and pull requests
through the API, and retries pages that need JavaScript or hide behind a cookie banner in a
headless Chromium. It browses anonymously, reaches only public addresses, and says so when a
page asks for a sign-in. A long page is cut and saved under `.out/` like any long result, so
the agent can grep it.

```bash
# BRAVE_API_KEY in .env for web_search; web_fetch needs no key
docker compose -f compose.yaml -f compose.web.yaml up -d --build
```

#### Servers that take and give files

Some servers move files through their own staging endpoint (`POST /attachments`, then
`GET`/`DELETE /attachments/{id}`), as [OneDrive MCP](https://github.com/MarimerLLC/onedrive-mcp)
and Adjutant do. Give such a server `Files`, and the bridge moves the bytes between it and the
workspace, so they never pass through the model:

```json
"drive": {
  "Url": "http://onedrive-mcp:8080/mcp",
  "Headers": { "Authorization": "Bearer the server's key" },
  "Files": {
    "Uploads": { "upload_file": "files" },
    "Downloads": { "download_file": { "mode": "stash" } }
  }
}
```

- **Uploads**: an item of the named array argument may be `{"path": "results/q4.pdf"}`, a
  workspace path. When the call runs (after the user approves it, if it needs approval), the
  bridge reads the file and sends it inline as `base64Content` up to `InlineMaxBytes` (256 KiB),
  or stages it on the server and sends its `attachmentId`.
- **Downloads**: the bridge sets the given arguments on every call to the tool. A result that
  names an `attachmentId` is fetched, saved as `inbox/<id>/<name>`, and dropped from the server;
  the result says where (`savedTo`).
- Large files are streamed, never held whole; the sandbox takes files up to 300 MiB.

The bridge reaches the workspace through the sandbox's file API with a token of its own
(`ROCKBOT_SANDBOX_BRIDGE_TOKEN`), which can read any workspace file and write under `inbox/`
only: nothing else, and no commands. Without it, servers with `Files` work, but a call that
needs to move a file fails and says why.

#### Servers that need you to sign in (OAuth)

For a server that uses OAuth, set `"Auth": "oauth"` and no `Authorization` header. The bridge
registers itself with the server's authorization server unless you give `OAuth.ClientId` (and
`OAuth.ClientSecret` for a confidential client); `OAuth.Scopes` are asked for when the server
doesn't say which it wants.

```json
"calendar": { "Url": "https://calendar-mcp.example.com/mcp", "Auth": "oauth", "AllowedTools": [ "list_events" ] }
```

Then sign in, in a browser on the computer that runs the stack:

```bash
rockbot signin calendar     # opens the sign-in page, waits until the bridge is connected
rockbot signin              # lists the servers that use OAuth and where each stands
rockbot signout calendar    # deletes the bridge's tokens for it
```

The browser comes back to the Host (`http://127.0.0.1:5295/mcp-oauth/callback` by default, the
one Host address that takes no token), which hands the code to the bridge. The bridge keeps the
tokens in its data volume, owner-only, and refreshes them; the Host and the model never see them.
Until you sign in, the agent is told to ask you to. If the Host is reached at another address,
set `ROCKBOT_OAUTH_REDIRECT_URI` in `.env`.

#### Approvals

A call that changes something waits for you. The bridge reads what each tool does from its
`readOnlyHint` and `destructiveHint` (no hints means destructive, as the MCP spec says).
Read-only calls run. Any other call, from the agent or from a script through `rb`, runs only
when one of your autonomy rules allows it. Otherwise it gets an id, and the agent is told it waits:

```bash
rockbot approvals                   # what waits, and the rules the bridge proposes
rockbot approve apr-1a2b3c4d        # runs the call once, now
rockbot reject apr-1a2b3c4d --reason "not to that address"
```

The outcome goes to the session that made the call, as an event labelled as data. Approving runs
the call exactly once: a second approval is refused. If the bridge stops while an approved call
runs, the session is told it may or may not have run, and the call is never run again. Approvals
nobody decides expire after `ApprovalDays` (default 7).

To fix an argument first (a recipient, a date, a message's wording), approve with your changes;
the call runs once with them, and the agent is told what you changed:

```bash
rockbot approve apr-1a2b3c4d --set to=alice@example.com --set "subject=Moved to Friday"
rockbot approve apr-1a2b3c4d --args changes.json     # {"to": "...", "cc": null}: null removes one
```

Only the keys you give change; the rest, hidden ones included, keep the agent's values. The bridge
checks the result against the tool's input schema (types, required, enums, no unknown keys when
the schema closes them) and refuses a misfit, leaving the call waiting. In the web UI, "Edit
arguments" on the card does the same. A rule proposal counts an edited call with the arguments it
ran with, yours.
Autonomy rules are yours: the agent can't add or change one. Each names a server, a tool (or
`*`) and, optionally, patterns its arguments must match (`*` and `?`, ignoring case):

```json
"Autonomy": [
  { "Name": "team mail", "Server": "mail", "Tool": "send_email", "Arguments": { "to": "*@example.com" } }
]
```

When you approve the same call three times in 30 days (`ProposalThreshold`), the bridge proposes
the rule that would have allowed them. It never adds the rule itself.

In the web UI, the Approvals panel (the shield in the header) lists the proposed rules, to accept or
dismiss, and the rules in force. The number on the shield counts proposed rules along with waiting
calls, and a notice under the header says when a new one arrives. From the command line,
`rockbot approvals` lists the proposals, and `rockbot rule accept|dismiss <KEY>` decides one.

Per server, `ToolEffects` overrides what a tool says it does (`"read-only"`, `"writes"` or
`"destructive"`). Set `"TrustAnnotations": false` for a server whose hints mean nothing, such as an
aggregator relaying other servers' tools; then every tool waits unless `ToolEffects` says otherwise.

To try it without a server of your own, add the test mailbox (`tools/RockBot.TestMcp`):

```bash
docker compose -f compose.yaml -f compose.testmcp.yaml up -d --build
```

#### Operations: slow tools in the background

A server whose tools can run as tasks (the MCP Tasks extension) gets `"Tasks": true`. Then a
call to a slow tool starts on the server and returns at once with an operation id (`op-…`); the
bridge checks on it and sends the result to the session that called, as an event, when it ends.
Tools the server runs at once answer as usual. An operation that hasn't ended after
`TaskTimeoutMinutes` (default 60) is cancelled on the server and reported timed out; one that
survives a restart of the bridge is checked again; one its server forgets is reported lost.

```bash
rockbot ops               # what is running; --all for recent ones that ended
rockbot cancel op-1a2b3c4d
```

Scripts see and stop their own session's operations with `rb ops list` and `rb ops cancel ID`;
`rb mcp call` exits 5 when a call went to the background. ("Own session" is the session the
script names, as for every `rb` call: it keeps scripts to their own work, but the sandbox has one
token, so it is not a wall between sessions.) When a background run ends, the
operations it started pass to the session that started the run. An ending (or any other event
from the bridge) for a session the Host no longer has goes to the `operations` session, whose
replies reach your notification feed, so nothing is dropped. The test MCP server's
`research` tool runs as a task, so `compose.testmcp.yaml` shows it.

#### Questions: only you answer them

A server may ask you something during a call (MCP elicitation), if its settings say
`"Elicitation": "ask-user"`; without that the bridge doesn't tell the server it can ask. The
question goes to your phone (when push is set up) and to the session, as a question operation;
the agent is told what is asked but can't answer it. A task's question survives a restart of the
bridge; a plain call that asks one waits in the background and is reported lost if the bridge
restarts first. The call's timeout doesn't count the time the question waits; a question nobody
answers in `QuestionHours` (default 24) lapses, and the server hears "cancel".

```bash
rockbot answer op-1a2b3c4d                 # shows the question and asks for each field
rockbot answer op-1a2b3c4d --set region=emea
rockbot answer op-1a2b3c4d --decline       # or: rockbot cancel op-1a2b3c4d
```

Answers are checked against what the server asked for, with nothing converted; a question that
asks for something like a password or a key is declined without reaching you; a link a server
asks you to open goes to you only, never to the agent. The agent asks its own questions with
`ask_user` from runs nobody is watching (a schedule, a background run); you answer those the same
way, with `--text`, and your reply comes back to the session that asked. The test server's
`market_report` tool asks which region the report should cover.

#### Watches: told when something changes

The agent's `watch` tool asks to be told when an MCP resource changes, on a server that offers
resource subscriptions (`subscriptions/listen`, protocol 2026-07-28). The bridge keeps one stream
open to each such server and reads a resource again when the server says it changed; if its
content differs from what the session last got, the session gets an event with the new content
and the instructions the watch was set with. The event says whose those are: set at your request
(in a conversation with you, or a background run started from one) or the agent's own note. A
change the session made itself, by a call that changes something, isn't news to it.

A watch survives a restart of the bridge, and every time a stream opens again the bridge reads
each watched resource, so a change missed meanwhile still arrives. A watch lasts `WatchDays`
(default 14) and setting it again renews it, up to `WatchMaxDays` (90) from when it was first
set; a session may have `MaxWatchesPerSession` (10). `rockbot ops` lists watches and
`rockbot cancel ID` stops one (the session is told). The test MCP server serves documents
at `fixture://watch/{name}`; `POST /fixture/watch/{name}` on it changes one as someone else would.

A server's `AutoWatch` rules set watches the model doesn't have to think of: after a call to one
of a rule's `Tools` succeeds, the calling session watches the rule's `Uri`, unless it watches it
already. `{name}` in the URI is filled from the call's result (the first JSON property of that
name) or its arguments, and the rule's `Instructions` count as yours. For a scheduler whose polls
the agent organizes:

```json
"scheduler": {
  "Url": "https://scheduler.example.com/mcp",
  "AutoWatch": [ {
    "Tools": [ "create_event", "propose_more_slots", "withdraw_slot" ],
    "Uri": "scheduler://events/{shortCode}/status",
    "Purpose": "a poll I organize",
    "Instructions": "When everyone has responded, or someone required can't make any time, tell me the tally and recommend a time. Don't finalize without me."
  } ]
}
```

### A2A agents

The agent talks to other AI agents over [A2A](https://a2a-protocol.org) with its `a2a_send` tool
(scripts: `rb a2a list` and `rb a2a send AGENT MESSAGE`), again only through the bridge, which
holds their keys. List them in `config/bridge.json` beside the servers:

```json
"Agents": {
  "social": { "Url": "https://social.example.com/a2a", "Headers": { "X-Api-Key": "the agent's key" }, "Effect": "writes" }
}
```

`Url` is the agent's JSON-RPC endpoint: messages and keys go only there, and the agent card is read
from that URL's origin (`/.well-known/agent-card.json`). `Effect` says whether a message needs your
approval, as for MCP tools: `writes` (the default) and `destructive` ask, `read-only` doesn't. An
agent can act on what it is told and the bridge can't see inside a message, so the default asks.
Autonomy rules name the agent as `Server` and `send` as `Tool`. An agent that answers at once
answers the call; one that takes a while runs as an operation, like an MCP task: the bridge
follows it (`GetTask`, after a restart too), stops it at `TaskTimeoutMinutes` (default 60), and
its answer reaches the session as an event. `TimeoutSeconds` (default 60) bounds each request.

An agent can ask for input on its task. The session gets the agent's question as an event, and the
model answers it with `a2a_send` and the operation id (`rb a2a send AGENT ANSWER --operation ID`):
the answer continues the agent's own task, never a new one. The deadline is paused while the agent
waits. The model answers what it knows and asks you, with `ask_user`, for what only you know. An
agent that asks for authorization fails the operation: rockbot can't sign in for it.

To try it, add the test agent (`tools/RockBot.TestA2A`) as `helper`: it answers at once,
researches slowly ("research …"), fails ("fail …"), and asks for input ("report …").

```bash
docker compose -f compose.yaml -f compose.testa2a.yaml up -d --build
```

### Other agents asking rockbot

Other agents can ask rockbot for something over A2A too. The bridge serves them on a listener
of its own, which offers only the agent card (`/.well-known/agent-card.json`) and the A2A endpoint
(`/a2a`); `compose.inbound.yaml` publishes it on `ROCKBOT_A2A_PORT` (default 5296, this
machine only). Each caller has a name and a key, which it presents as `X-Api-Key` or a bearer
token; unknown callers are refused:

```json
"Inbound": {
  "Callers": { "social": { "Key": "the key you gave it" } },
  "PublicUrl": "https://rockbot.example.com/a2a"
}
```

A caller's conversation (its `contextId`) is a session of its own, of kind `a2a`; its message is
labelled as that agent's words, not yours, so it is never your instruction or approval, and
anything consequential it leads to waits for your approval as usual. What only reads doesn't wait:
a caller can have the agent look in its memory, workspace or read-only tools and answer from them,
so add only callers you trust with what the agent can read. The run's reply is the
answer to the caller's task. The model can ask the caller for something first (`a2a_reply`); the
caller's answer continues the same session. A task waits up to `ReplyTimeoutMinutes` (default 30)
for its answer, and the open ones are lost if the bridge restarts. A reply that comes after the
caller stopped waiting goes to your feed instead.

```bash
docker compose -f compose.yaml -f compose.inbound.yaml up -d
```

### Push notifications

The bridge pushes to your phone through [ntfy](https://ntfy.sh): an approval waiting, a rule it
proposes, and what the agent sends with its `notify_user` tool. Set it up in
`config/bridge.json`; the token is a credential, so it stays with the bridge:

```json
"Push": { "Url": "https://ntfy.example.com", "Token": "tk_...", "Topic": "rockbot", "ApprovalTopic": "rockbot-approvals" }
```

Subscribe to the topics in the ntfy app. An approval's push names the call and the commands to
decide it; its arguments are left out unless you set `"IncludeArguments": true`, since the push
server sees what it carries. `notify_user` is limited to `NotifyPerHour` (default 20), and
scripts in the sandbox can't push. To try it with a local ntfy server instead of your own:

```bash
docker compose -f compose.yaml -f compose.ntfy.yaml up -d --build
curl -s "http://127.0.0.1:5298/rockbot/json?poll=1&since=all"
```

### Following your location

The agent's clock can follow you when you travel. The bridge reads your latest fix from an
[OwnTracks Recorder](https://github.com/owntracks/recorder) (the phone app posts to it; the
`rockbot-v1` branch's `docs/user-location.md` covers setting both up). Set it in
`config/bridge.json`:

```json
"Location": { "BaseUrl": "http://owntracks-recorder:8083", "User": "alice", "Device": "phone" }
```

`Device` may be left empty for the newest fix across your devices; `Username` and `Password` are
for a proxy with basic auth in front of the Recorder. Only your time zone, city and country leave
the bridge, never coordinates or a street address. The Host asks every `Kernel:LocationPollMinutes`
(default 5). With a fix newer than `Kernel:LocationMaxAgeHours` (default 72), the prompt's date
line names your city and current zone and message times are in that zone; `Kernel:HomeTimeZone`
stays your home zone (the daily spend cap counts home days). A schedule created with
`time_zone: local` fires in your current zone, so a repeating one moves when you travel; other
schedules keep the zone they were made in. With no `Location`, nothing changes.

### Schedules

The agent creates schedules with its `schedule` tool; you manage them from the CLI or the web
client's Schedules tab:

```bash
rockbot schedules                           # when each fires and what it does; --all for ended ones
rockbot schedule pause schedule-1a2b3c4d    # it stops firing until resumed
rockbot schedule resume schedule-1a2b3c4d   # it fires again, from now
rockbot schedule update schedule-1a2b3c4d --cron "0 8 * * *"
rockbot schedule cancel schedule-1a2b3c4d   # it never fires again
```

Updating keeps the schedule's id and its session's history; a paused schedule's missed fires are
not caught up on resume. `GET /schedules`, `PATCH /schedules/{id}` and the pause, resume and
cancel endpoints on the Host do the same over JSON.

### Usage

Every model call's tokens and estimated cost are recorded by the Host as it happens, so usage
never depends on asking the model:

```bash
rockbot usage                      # last 24 hours, 7 and 30 days; by model; the newest runs
rockbot usage --days 30 --runs 50 --session cli
```

`GET /usage` on the Host returns the same as JSON.

### Running the Host from an IDE

`compose.debug.yaml` starts only the bridge and the sandbox, on 127.0.0.1:5296 and :5297, which
the Host's `appsettings.json` points at. Give the Host the tokens from `.env` with user-secrets
(`Host:AccessToken`, `Bridge:Token`, `Sandbox:Token`) and run it with `dotnet run`. In this setup
the Host is not contained; use it for debugging.

### Running it on Kubernetes

`deploy/k8s/` has the same three containers as Deployments in their own namespace, with a
NetworkPolicy in place of Compose's internal network (here the Host gets no route out either) and
a tailscale Ingress for the Host. See [deploy/k8s/README.md](deploy/k8s/README.md).

## Status

Phases 1 (the kernel), 2 (the bridge), 3 (operations: MCP tasks, questions and watches) and 4
(A2A, out and in) are done: see the [scorecard](docs/scorecard.md) and the
[phase 4 plan](docs/phase-4-plan.md).

Phase 5 (side by side with RockBot v1, on real accounts) is closed. It ended early, when v2
replaced v1 on 2026-12-18, so its week-long briefing comparison was not finished: see
[how phase 5 ended](docs/phase-5-plan.md#how-it-ended). Phase 6, the decision whether to replace v1,
was yes, and it is done: v2 is the RockBot that runs day to day. The scorecard lists
[what live use has shown since](docs/scorecard.md#live-use-after-the-side-by-side-run), and the few
checklist items that have only passed on test servers.

Version 1.0.0 is in preview.

## Releases

A release is a branch `release/v<version>` pushed from `main`, where `<version>` matches
`<Version>` in `Directory.Build.props` (bump that in a PR first). The `Release` workflow builds
and tests, pushes `ghcr.io/marimerllc/rockbot-{host,bridge,sandbox,web,ui}:<version>` and creates
the GitHub release `v<version>` (marked a pre-release when the version has a suffix such as
`-preview.1`). Point the `images:` of your kustomize overlay or `ROCKBOT_IMAGE_TAG` at it.

## License

MIT. See [LICENSE](LICENSE).

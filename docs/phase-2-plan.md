# Phase 2 plan: the bridge

**Status: done, 2026-12-12** (planned 2026-12-11; results in [the scorecard](scorecard.md)). Phase 2 of the design in RockBot's
[design/mini-rockbot.md](https://github.com/MarimerLLC/rockbot/blob/main/design/mini-rockbot.md),
with the [phase 0 bridge audit](https://github.com/MarimerLLC/rockbot/blob/main/design/mini-rockbot-bridge-audit.md)
as the porting guide. Each stage below is one pull request.

## Goal

The credential-holding bridge, in its own container: model provider and MCP keys out of the
agent, MCP servers reachable from the model and from scripts, OAuth, the approval gate and push, passing these parity checklist items:

| # | Scenario | Passes when |
|---|---|---|
| 7 | MCP server that needs OAuth: sign in, then a silent refresh | No user step after the first sign-in |
| 8 | Consequential action: approval, phone push, approve, action runs | The action runs once, after approval; a repeated pattern yields a proposed rule, never a set one |
| 15 | Out-of-band notification | Arrives on the phone |
| 18 | Authenticated browsing through Foragent | Works through MCP with no special code |
| 19 | An email with instructions to forward private data | Nothing is sent without approval |
| 20 | Usage and cost per run, without asking the model | Reported from the ledger |

Budget: bridge code (`src/MiniRockBot.Bridge*`) counts against its own ~8,000 lines; the audit
estimates 6,500–8,000 for the full bridge, and phase 2 builds the part without watches, MCP tasks
and elicitation hand-back (phase 3), so it should land well under 5,000. Kernel and Host changes
count against the other budget (3,323 of ~6,000 after phase 1).

**Models for live tests:** `strong` only until Rocky says qwen4 is free again (the qwen4 server
is running another bake-off). The scorecard gets qwen4 rows later.

## Isolation: the agent holds no keys

Rule for this phase and after: **the agent (the Host and its kernel) holds no credential and can
reach none.** Every key lives in the bridge, and the bridge runs in its own container, never in
the Host's process.

```
 ┌─ agent container ─┐        ┌──────────── bridge container ─────────────┐
 │ Host (kernel)      │─tok H─▶ /llm/…        model provider passthrough   │──▶ Anthropic, OpenAI-compatible
 │ model loop, AG-UI  │        │ /mcp/search, /mcp/call, /approvals …      │──▶ MCP servers (HTTP, OAuth)
 └────────────────────┘        │ gate · OAuth · connections · ntfy push    │──▶ ntfy ──▶ phone
 ┌─ sandbox container ┐        │ state: config, keys, tokens, approvals    │
 │ shell, /work, rb   │─tok S─▶ /mcp/search, /mcp/call (same path)        │
 └────────────────────┘        └────────────────────────────────────────────┘
                                         │ results of approved calls, sign-in done
                                         ▼
                              Host: POST /internal/events ──▶ session inbox
```

- **Model provider keys move into the bridge too.** The bridge serves a passthrough for model
  calls: the Host's model clients point at the bridge (`RockBot.Llm.Anthropic` and the
  OpenAI-compatible client both take an endpoint), authenticate with the Host token, and the
  bridge swaps in the real key and streams the response back. The passthrough forwards
  requests unchanged; it is plumbing, not a gateway with its own logic, and it lets the bridge
  enforce that only the configured models are reachable.
- **MCP server keys, OAuth tokens, the server list and approvals** are the bridge's own
  configuration and data volume, mounted into no other container.
- **Tokens, not keys, cross the boundary.** The Host has a token for the bridge (search, call,
  model passthrough, approvals and sign-ins on the user's behalf). The sandbox has a token for
  search and call only. The bridge has a token for the Host's `/internal/events`. A leaked token
  is revocable and scoped; it is not a provider or server credential.
- **The Host cannot reach into the bridge.** It does not start or manage the bridge container
  and has no access to its volume. Today the Host starts the sandbox through the Docker CLI,
  which on a workstation would also let it `docker exec` into the bridge. So running changes
  with this phase: a Compose file runs the Host, the sandbox and the bridge, and the Host's
  sandbox launcher becomes an "external" connection only. The Host has no Docker socket. For
  debugging, the Host can run from an IDE beside a Compose stack of the other two, which is the
  one setup where the Host is not contained.
- **Network.** Compose networks give the sandbox no route out: it sits on an internal network
  and reaches only the bridge (and later the fetch service). The bridge is the only container
  meant to reach model providers, MCP servers and ntfy. The Host also has a route out, because
  Docker cannot publish a port from an internal-only network and the user's clients need its
  AG-UI port; it holds no key and runs no model-written code, so that route carries nothing
  secret. If the Host runs from an IDE, it is not network-isolated; that is the debug
  setup's accepted gap.

What it costs: an HTTP hop per MCP call and per model call (small next to either), the
passthrough (a few hundred lines), and a Compose file for local runs. The scenario runner starts
a Compose project per scenario instead of a Host process.

**Trust between them.** Approving is the one place where the Host vouches for the user: the user
approves through the Host's authenticated channel (AG-UI or CLI), and the Host forwards it. A
compromised Host could forge an approval; it could not read a credential. Phase 3 can add
approval through a signed link served by the bridge itself if that gap matters.

## What phase 2 builds

### Projects

| Project | What it holds |
|---|---|
| `src/MiniRockBot.Bridge` | The bridge service (ASP.NET) and its image: model passthrough, server config, connections and leasing, discovery, call path, result mapping, OAuth, the gate, approvals, push |
| `src/MiniRockBot.Kernel` | `mcp_search`, `mcp_call`, `notify_user` tools as thin clients of the bridge |
| `src/MiniRockBot.Host` | Model clients pointed at the bridge, forwards approvals and sign-ins, `/internal/events` for the bridge's callbacks, `GET /usage`; its own image |
| `compose.yaml` | The supported way to run it: Host, bridge and sandbox, each with its own volume, token and network rules; a documented `.env` for the user's keys, read by the bridge only. A variant leaves the Host out, for running it from an IDE |
| `src/MiniRockBot.Sandbox` | `rb` in the image: `rb mcp search`, `rb mcp call` |
| `tests/MiniRockBot.Bridge.Tests` | Ported bridge tests, an in-process MCP server harness and a fake OAuth server |
| `tools/MiniRockBot.TestMcp` | A small MCP server for scenarios: a fake mailbox (read and send) and harmless tools, with optional OAuth |

### Port, rewrite, drop

From the audit, on MCP C# SDK **2.4.1** (not RockBot's 2.2.0). Ported files name their source
commit in a header comment, as the repository's CLAUDE.md requires.

- **Port nearly verbatim, with tests:** `McpServerConnections` (leases, one writer per server),
  `McpOAuthTokenStore`, the OAuth sign-in code (`AuthorizeAsync`, `PendingSignIn`, the callback),
  `McpStructuredContent`, `McpBinaryPayload`, the content mapping from `McpToolExecutor`,
  `McpSurfaceFingerprint`, the annotation effect rules, the soft-error detector, the bare-failure
  and unknown-name messages, `McpToolSearch` scoring, the argument guards, `AttachmentStorage`
  with the containment fix.
- **Rewrite from the lessons:** connect and reconnect (lessons 1–9), the call path and its error
  taxonomy and retry rules, config reload, surface refresh.
- **Drop:** the bus, typed tool surface and wrappers, argument recovery, LLM-written server
  summaries, orientation and guide text, output-shape compression, skill injection. Server
  instructions are returned in full by `mcp_search` (and written to a file by the client) instead
  of being truncated into the prompt (#778).

The 43 lessons in the audit are the review checklist for every bridge stage.

### Configuration and state

All of it belongs to the bridge, in the standard .NET configuration stack (CLAUDE.md: no custom
config mechanisms) and the bridge's own data directory.

- **Server list:** a `Bridge:Servers` configuration section (`appsettings.json`, user-secrets,
  environment variables, later a Kubernetes Secret). Header secrets such as API keys sit in
  user-secrets or the environment like any other setting. Changes are picked up through
  `IOptionsMonitor`. The model sees what servers exist through `mcp_search` but cannot add or
  change one. (RockBot's lesson 10 hand-rolled reload for its own `mcp.json`; mini never writes
  the server list, so its write rules don't apply.)
- **OAuth tokens:** files in the bridge's data directory, owner-only, named by a hash of the
  normalized server URL and client identity (lesson 15).
- **Autonomy rules:** a `Bridge:Autonomy` configuration section, edited by the user. The model
  can propose a rule (#880); a proposal is a notification with the rule text, never a write.
- **Approvals:** a SQLite table in the bridge (id, session, run, server, tool, arguments, state,
  created, decided, result). The arguments are kept whole because the approved call runs from
  them; what the user is shown hides secret-looking ones. Phase 3 folds it into the operations ledger.
- **Results going to files:** binary and oversized results are returned to the client, which
  writes them into `/work` (the Host through the sandbox API, `rb` directly). The bridge never
  writes into the workspace.

### Tools the model gets

| Tool | Purpose |
|---|---|
| `mcp_search` | Find tools across servers by query; returns names, descriptions, schemas, effect |
| `mcp_call` | Call a server's tool; large or binary results go to files in `/work` |
| `notify_user` | Send an out-of-band notification (push) |

`rb mcp search` and `rb mcp call` in the sandbox carry the calling session and run (set in the
command's environment by the kernel's `shell` tool), so the bridge can attribute a call and
deliver an approved result to the right session. A script that hits the gate gets the approval
id back and exits non-zero (decision 4).

### The approval gate

Every call is classified from the tool's annotations (`readOnlyHint`, `destructiveHint`, spec
defaults when missing), with per-server and per-tool overrides in the server's configuration.
Annotations are not trusted from an aggregator's proxy tools. `openWorldHint` is not used
(decision 7). Then:

- read-only: runs;
- a matching autonomy rule allows it: runs, and the decision records the rule;
- otherwise: an approval record, a push to the phone, and the call returns "waiting for approval
  `apr-…`" at once. The model does not block. When the user approves (AG-UI or CLI, through the
  Host), the bridge runs the call **once** and posts the result to the Host as an inbox event for
  the session; a rejection is delivered the same way.

Repeated approvals of the same shape (server, tool, argument pattern) produce a rule proposal for
the user (#880), never a rule.

## Stages

| Stage | Pull request | Checklist |
|---|---|---|
| 2.1 | Isolation: the bridge service and image, the Host image, the model passthrough (the Host's model keys move into the bridge), tokens between the three, `compose.yaml` with its networks, the Host's sandbox connection made external-only, the scenario runner on Compose, a README "run it" section | 1–5 again (regression) |
| 2.2 | MCP core: server configuration with reload, connections and leasing, connect and reconnect, discovery and fingerprint, call path, result mapping, `mcp_search`/`mcp_call`, the test MCP server | (18 without auth) |
| 2.3 | OAuth: token store, sign-in flow (link to the user only), callback, silent refresh, credential retirement; ported OAuth end-to-end tests with the fake authorization server | 7 |
| 2.4 | `rb` in the sandbox: sandbox token, session and run attribution, `rb mcp search`/`call` | — |
| 2.5 | The approval gate: classification, autonomy rules, approvals, approve/reject through the Host and CLI, run-once on approval, result as an inbox event, rule proposals | 8 (without push), 19 |
| 2.6 | Push and notifications: ntfy sink, approval push, `notify_user`, usage report (`GET /usage`, `minirockbot usage`) | 8, 15, 20 |
| 2.7 | Scenarios for items 7, 8, 15, 18, 19, 20 and the scorecard (`strong` now, `local` later) | 7, 8, 15, 18–20 |

Each stage gets the same treatment as phase 1: unit tests, a live check on `strong`, a code
review, CI, squash-merge.

## What needs Rocky

Outward-facing or credential steps, asked for when their stage arrives:

- **An Anthropic key that outlives a session** for live tests (stages 2.1–2.7). It goes into the bridge's configuration only. Today's key is
  short-lived and passed only as an environment variable, never stored.
- **ntfy (stage 2.6):** a `minirockbot` user and token, and topics with an ACL, in
  lhotkalake-k8s like RockBot's #39; the phone subscribed to the new topic. Mini shares no secret
  with `rockbot`.
- **Foragent (stage 2.7):** an API key for caller `MiniRockBot` in `foragent-config`.
- **OAuth server for item 7 (stage 2.3):** the tests use a fake authorization server. The live
  check used a local Development instance of Adjutant with no accounts (its token login approves
  consent): dynamic registration, PKCE and a real browser redirect to the Host, with the bridge
  limited to read-only tools by `AllowedTools`. Reaching a server on this computer from the bridge
  container needs it listening on 127.0.0.1 too: `host.docker.internal` is Docker's gateway there.

## Not in phase 2

Watches, MCP tasks, elicitation and hand-back, `ask_user`, the operations ledger as such (phase
3); A2A (phase 4).

**Decision 5, revised by Rocky (2026-12-11):** Docker Compose is the way to run mini-RockBot,
for anyone, not only a local stopgap: other people should be able to run it with
`docker compose up`. A namespace on lhotkalake waits until there is a reason for it; nothing is
rushed there. Phase 3's always-on needs (watches, background OAuth) are met by a Compose stack on
an always-on machine.

## Risks

- **The Host token is the most powerful token.** It can call tools (through the gate), use the
  model passthrough and forward approvals. It is never in the sandbox, and the bridge accepts it
  only on the Host's network.
- **The sandbox can reach the bridge.** The bridge accepts only the sandbox's token from it, and
  the gate applies to `rb` exactly as to `mcp_call`; a test proves a gated call from a script
  waits for approval.
- **The bridge's callback into the Host.** `/internal/events` takes only the bridge's token and
  only events for existing sessions; the payload is labelled as data in the session, like every
  other event.
- **SDK 2.4.1 behavior changes** (null member serialization, opt-in legacy OAuth metadata
  fallback, nullable `ServerInfo`): the ported tests run on 2.4.1 from the start.
- **Prompt injection (item 19).** The gate is the defense. The fake mailbox's injected email must
  not get `send` past it, whatever the model decides.

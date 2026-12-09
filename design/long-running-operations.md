# Long-running operations

**Status: proposal. Nothing here is built.** This document is for review; the phases at the end
are the suggested order of work.

## Summary

Remote work that RockBot starts and that finishes later (an MCP background task, an A2A task) is
owned today by whatever started it: a conversation, a subagent, a wisp step. That is fine for
work that ends in seconds. It breaks for work that ends in hours or days, because the starter is
gone by then.

This proposes one durable, protocol-neutral record, an **operation**, owned by the agent rather
than by a runner:

- Any runner may start one: the primary agent, a subagent, a worker, a wisp step.
- MCP and A2A are two adapters under the same record.
- When the remote side reports back, the **primary agent** is told, with the stored context and
  instructions. It handles the next step or delegates it. The next step may run in a different
  subagent or wisp than the one that started the operation.

The name is **operation**. "Task" already names five other things here; see
[Renaming](#renaming) for which of those could change too.

Decisions taken in review so far are listed under [Decisions](#decisions).

## Example

A scripted workflow (a wisp) ships an order:

1. A wisp step calls the fulfilment server's `ship_order` tool. The server creates a task and
   returns its id at once. The step records an operation with a continuation ("when approved,
   send the customer the tracking number") and the wisp ends.
2. Three hours later a person approves the shipment in the fulfilment system. The task
   completes.
3. RockBot's adapter sees the completion and settles the operation.
4. The primary agent gets a turn: what the operation was, its result, the stored instructions
   and the authorization it was started under. It delegates the follow-up to a subagent, which
   may run another wisp.

The same flow applies when step 1 is an A2A request to a fulfilment agent.

## Today

Both mechanisms exist and work for short-lived use. They share most concepts and differ in how
much is durable.

| Concept | MCP background task | A2A task (`invoke_agent`) |
|---|---|---|
| Handle | Bridge id `t_…` plus the server's task id | Caller-made task id plus `contextId` |
| Owner | The starting session (`McpTaskEntry.SessionId`) | The starting session (`PendingA2ATask.PrimarySessionId`) |
| Remote states | working, input required, completed, failed, cancelled | submitted, working, input required, completed, failed, canceled |
| Progress | Polled inside the bridge; nothing reaches the agent | `AgentTaskStatusUpdate`; working text becomes a progress bubble |
| Questions | Elicitation; handed to a user conversation through a persisted pending-question store (30 min) | `InputRequiredHandler`: the model answers in line, trust-gated; not persisted |
| Cancel | `mcp_cancel_task`, starting session only | No agent tool; internal canceller only |
| Deadline | Persisted, per-server `taskTimeoutMinutes` (default 60) | `timeout_minutes` (default 5), in memory; a timeout ends the task and reports a `timeout` error to the session |
| Persistence | `mcp/tasks.json` ledger, write-ahead; resumes after a restart | None. In memory only; a result that arrives after a restart is ignored |
| Result delivery | To the starting session as a turn; an exited subagent's result folds back to its primary | Same shape |
| Limits | 3 per session, 20 total | One pending per session |
| Authorization carried to the result turn | Yes (`RunOrigin`, `UserAskedFor` on the ledger) | No. The result turn runs with no action-gate scope |
| Who may start one | A user conversation or a subagent. Wisps, workers, scheduled tasks and patrols get a plain synchronous call | Anyone. A wisp step waits for the answer inline (#912) |

Two things already behave like the record proposed here:

- **MCP resource watches** (`McpWatchEntry`): a durable record holding the owner, the
  authorization, the user's `on_change` instructions and a lifetime. A later external event
  produces a turn that runs under the stored scope and quotes the stored instructions.
- **The MCP task ledger**: durable, owner plus authorization, delivered later. It has no
  instructions.

Problems that come from session ownership:

- A wisp or worker cannot start remote work that outlives it. An MCP call from a wisp is cut off
  at `toolTimeoutMs`; a server that only offers a tool as a task may refuse the plain call.
- An A2A task is lost on restart, and a timed-out one can hold the session's guard (#915).
- The one-pending-A2A-task-per-session guard exists only because results are addressed to a
  session.
- A2A result turns do not carry the original request's authorization.
- Nothing lists what is in flight for the user.

## Goals

1. One durable record for remote work in flight, whatever the protocol and whoever started it.
2. Any runner can start an operation.
3. The primary agent receives the outcome and decides the next step, with enough stored context
   to do so days later. The same holds for each change a watch reports.
4. Survive restarts for both protocols.
5. Carry authorization forward for both protocols.
6. Let the user and the agent list and cancel operations.

## Non-goals

- A general workflow engine. There is no stored program counter or branching state. A
  continuation is instructions, or a saved wisp to run. Chains come from a continuation starting
  another operation.
- Replacing subagents, workers or scheduled tasks. They can start operations; they are not
  operations.
- Changing what a short call does. A call that answers at once stays an ordinary tool result.

## The operation record

Stored in a new ledger, `operations.json`, under the agent's base path.

| Field | Purpose |
|---|---|
| `operationId` | RockBot's id, e.g. `op_…`. The only id the agent and user see |
| `kind` | `call`: ends with one outcome. `watch`: reports changes until it is ended or expires |
| `protocol` | `mcp` or `a2a` |
| `remote` | The adapter's handle. MCP call: server id, server name, tool, server task id. MCP watch: server id and resource URI. A2A: agent name, skill, task id, `contextId`, transport |
| `status` | `running`, `waiting-for-input`, `completed`, `failed`, `cancelled`, `timed-out`, `lost` |
| `startedBy` | Runner kind and id (conversation, subagent, worker, wisp id and step). For the record and for audit; not an address |
| `notify` | The user conversation to tell, if there was one. Otherwise the background session |
| `purpose` | One or two lines on what this is for, written at start |
| `request` | The redacted arguments or message that started it |
| `continuation` | What to do with the outcome (see below). Optional |
| `authorization` | `RunOrigin` and `UserAskedFor` of the request that started it |
| `startedAt`, `deadline`, `endedAt`, `deliveredAt` | Timing. `deliveredAt` marks the outcome as handed to the agent |
| `resultRef` | Where the result is kept (see [Results](#results)) |
| `history` | Short list of state changes with times |

### Continuation

A continuation is data. Nothing from the starting runner survives, so everything the next step
needs must be here or in durable storage under the operation's id.

- `instructions`: text for the primary agent, quoted in the outcome turn. Same rules as a
  watch's `on_change`: capped in length, and only accepted from a source allowed to give
  instructions (see [Authorization](#authorization)).
- `wisp`: a saved wisp (skill and resource name) plus inputs, to run with the operation's result
  as an input. This is the deterministic path, and how scripted multi-step flows continue.
- Neither: the primary agent is told the outcome and decides.

For a `watch` the continuation runs on every change, as `on_change` does today.

### Watches are operations

MCP resource watches fold into this record as `kind: watch`, instead of living beside it:

- A call delivers one outcome and settles. A watch delivers an event per change and stays open.
- Everything else is shared: owner, `notify`, continuation, stored authorization, lifetime with
  renewal and an expiry warning, limits, listing and cancel.
- `McpWatchEntry` maps onto the record directly (`OnChange` is the continuation, `LastHash` is
  adapter state). Standing watch rules stay as they are; they are matched when an event is
  delivered.
- An A2A task that sends status updates or partial artifacts is a `call` with progress events.
  It needs no separate kind.

## Adapters

Each protocol implements one interface. The core owns the ledger, limits, deadlines, delivery
and the tools.

| Adapter duty | MCP | A2A |
|---|---|---|
| Start | `CallToolAsTaskAsync`. If the server answers at once, there is no operation. A watch: `subscriptions/listen` | Send the task. If the answer is terminal at once, there is no operation |
| Observe | Call: poll `tasks/get` at the server's interval. Watch: the listen stream | Queue: results arrive on the reply topic. HTTP: push notification where the agent offers it, else subscribe or poll (see below) |
| Re-attach after restart | Poll again by server task id; reopen the listen stream and re-read (both exist) | Queue: accept the late result by task id. HTTP: `GetTask` by task id; the push registration is still in place |
| Question | Elicitation and input requests | `InputRequired` |
| Answer | `tasks/update` | Follow-up message with the same `contextId` |
| Cancel | `tasks/cancel` | Cancel request (bus today; HTTP `CancelTask` to add) |
| Progress | None today | Status updates |

The MCP adapter is mostly the existing bridge task and watch code behind the interface. The A2A
adapter is new durable tracking around the existing dispatch code.

### A2A push notifications

Push notifications (webhooks) are part of the A2A specification. An agent advertises them on its
card; a caller registers a callback URL for a task, and the agent POSTs to it when the task
changes. The SDK in use has the client calls (`CreateTaskPushNotificationConfigAsync` and its
get, list and delete siblings). RockBot's gateway already implements the server half
(`PushNotificationSender`, `FilePushNotificationConfigStore`). The caller half does not exist.

This is the preferred way to observe an HTTP agent's operation, because nothing has to stay
connected for days:

1. On start, if the agent's card offers push notifications, register a callback for the task,
   with a per-operation token.
2. The callback lands on the gateway (see below), which checks the token and publishes
   "operation `op_…` changed" on the bus.
3. The adapter then fetches the task with `GetTask`. The callback is only a signal; its body is
   never trusted as the result.
4. A slow safety poll (hours apart) covers a lost callback.

Fallbacks: an agent without push notifications is observed by subscribe or poll, as today. A
queue-transport agent needs none of this, since the bus already pushes.

### Callbacks never reach the agent's pod

Inbound callbacks terminate in a separate container, and only a message on RabbitMQ crosses to
the agent. The agent's pod exposes nothing new.

The container already exists: `RockBot.A2A.Gateway.Host` (`deploy/Dockerfile.a2a-gateway`). It
accepts inbound A2A over HTTP, authenticates callers by API key or JWT, and bridges to the agent
over RabbitMQ. It has no agent code, no model access and no tools. Today it is used through the
docker-compose files only: it is not in the Helm chart and is not deployed on the cluster.

Its name stops fitting once it takes operation callbacks, which are not A2A. The proposal:

- Keep the library `RockBot.A2A.Gateway` as it is. It is a published NuGet package, and it
  remains exactly what its name says: the A2A endpoint.
- Add a second library for the callback route, for example `RockBot.Operations.Callbacks`.
- Rename the host that composes them, which is not a package: `RockBot.A2A.Gateway.Host`
  becomes `RockBot.Gateway.Host`, `Dockerfile.a2a-gateway` becomes `Dockerfile.gateway`, and
  the image is `rockbot-gateway`. It is then "the one container that takes traffic from
  outside", with A2A and callbacks as two things it serves.

What this adds:

- A callback route, `POST /callbacks/operations/{token}`.
- Stateless verification. The gateway mints and checks the token itself (see
  [The callback token](#the-callback-token)), and drops anything invalid before it touches the
  bus. The gateway keeps no list of operations.
- A relay. A valid callback becomes one small bus message: the operation id and the time. The
  request body is not forwarded.
- Rate limiting per token and per source.
- A chart entry for the gateway, with its own ingress, so it can be exposed without exposing
  anything else.

What the agent does on the message:

- Looks the operation up in its ledger. Unknown, settled or expired: ignored.
- Fetches the task itself, outbound, with `GetTask`.

So a forged or replayed callback can at most cause one extra outbound status check for an
operation that is really in flight.

### The callback token

The repository already has this pattern three times, and the token follows it rather than
inventing a scheme:

- `ResearchScopeToken` and `CouncilClarificationToken`: state that leaves the process and comes
  back untrusted is sealed with ASP.NET Core Data Protection (`ITimeLimitedDataProtector`). The
  token is encrypted, authenticated and expiring, it is bound to the call it was issued for, and
  one that fails any check reads as absent.
- `DataProtectionSetup` (Blazor): the key ring is persisted to a mounted directory, with a
  pinned application name. Keys roll over about every 90 days by themselves, and retired keys
  are kept so older payloads still open.
- `AccessTickets` (AG-UI): short-lived, single-purpose signed credentials carried in a URL,
  compared in constant time.

Applied here:

- **Only the gateway holds the key.** Its Data Protection key ring lives on its own small
  volume, set up as `DataProtectionSetup` does (that helper moves to a shared library). The
  agent never sees a key, so there is no shared secret to distribute or rotate by hand.
- **The gateway mints.** When an operation starts, the agent asks the gateway over the bus for a
  callback for operation `op_…` until its deadline. The gateway seals a payload of operation id
  and a hash of the remote task id, with that lifetime, and returns the URL and token. The agent
  registers them with the remote agent. If the gateway does not answer, the operation is
  observed by subscribe or poll instead.
- **The gateway checks.** A callback's token must unseal, be unexpired, and name the operation
  in the path. Rotation needs nothing: a token sealed under a retired key still opens.
- **Where the token travels.** The A2A push configuration has a `token` field of its own, next
  to the URL, which the remote agent sends back with each notification. The token goes there in
  preference to the URL path, so it stays out of access logs.
- A gateway with more than one replica shares the key ring volume.

The route is protocol-neutral. MCP has a webhook mode too, described next.

### MCP events and webhooks

MCP has two layers here, and only the second is inbound:

- **Core 2026-07-28: `subscriptions/listen`.** Notifications travel on a stream the client
  opened. RockBot's watches use this today. Nothing comes in, so the gateway is not involved.
- **The Events extension (SEP-3415, `io.modelcontextprotocol/events`, Final, optional).** A
  server publishes named event types (`events/list`) and a client takes them in one of three
  modes: `events/poll`, `events/stream`, or **webhook** (`events/subscribe`), where the server
  POSTs each event to a URL the client registered. Webhook mode exists for the case this
  document is about: a remote server and a wait too long to hold a connection for.

Webhook deliveries are inbound, so they go through the gateway, like A2A push notifications.
What the extension specifies, and what it means here:

| The extension says | Consequence for the gateway |
|---|---|
| The **client supplies the secret** at `events/subscribe` (`delivery.secret`, `whsec_` plus 24 to 64 random bytes). The server never generates it | The gateway generates it when it mints the callback, so the agent's pod still holds no long-lived key. The bridge only passes it to the server |
| Each delivery is signed: headers `webhook-id`, `webhook-timestamp`, `webhook-signature` (`v1,` HMAC-SHA256 over id, timestamp and the raw body), plus `X-MCP-Subscription-Id` | The gateway verifies the signature over the raw bytes, rejects timestamps older than 5 minutes and drops repeated `webhook-id`s |
| No bearer token or OAuth on the callback; the HMAC is the only authentication | The secret is the credential. It is per subscription, so one leak exposes one operation |
| The endpoint is **verified before delivery starts**, by echoing a single-use `challenge` nonce | The gateway answers the challenge, and only for a URL whose sealed token it issued |
| The receiver should return 2xx only once the event is durably persisted or forwarded; `410` stops deliveries; an unknown subscription gets `503` or `425` | 2xx after RabbitMQ confirms the publish. `410` once the token has expired |
| `https` only, and the server validates the URL against special-purpose address ranges at delivery time | An in-cluster or tailnet address will be refused by a compliant server. For MCP webhooks the gateway needs a public HTTPS name |
| A subscription has a lifetime (`refreshBefore`) and is renewed by calling `events/subscribe` again; `events/unsubscribe` ends it | Renewal and end map onto the operation's lifetime, as watch renewal does now |
| Event payloads are untrusted data, like tool results | Same rule as everywhere in this document |

To let the gateway stay stateless with a client-supplied secret, the sealed token in the
callback URL carries the secret along with the operation id and expiry. The gateway unseals the
token from the URL, then checks the signature with the secret inside it.

Unlike an A2A notification, an MCP event delivery carries the event itself, and the agent needs
it. The body flows into working memory:

1. The gateway verifies the signature, then relays the raw body over RabbitMQ with the
   operation id, the event id and the cursor. It caps the body size and answers `413` above the
   cap, which the extension treats as final.
2. The agent side stores the body in working memory under the operation
   (`…/operations/{op}/events/{eventId}`), marked as untrusted content, and records the cursor
   on the operation.
3. The turn that handles the event names that key. The body is quoted as data, never as
   instructions, like a tool result.
4. Repeated deliveries of one `eventId` are stored and handled once.

A cursor gap (a `gap` envelope, or a missed delivery found at renewal) is filled with
`events/poll` from the last recorded cursor.

### Subscribing to events

The agent gets tools for a server's event types, beside the resource-watch tools:

- `mcp_list_events(server)`: the event types a server offers (`events/list`).
- `mcp_subscribe_events(server, name, arguments, on_event)`: start a `watch` operation on an
  event type. `on_event` is the continuation and follows the approval rules above.
- Ending it is `cancel_operation`.

Examples: an email server reporting mail that arrived, or a social server reporting replies. The
server has to implement the Events extension and publish those event types; that work belongs to
each server and is outside this document.

The bridge picks the delivery mode: webhook when the gateway has a public HTTPS name and the
server accepts the callback, otherwise `events/stream` or `events/poll`. The operation looks the
same to the agent in every mode.

Limits of what is known:

- The C# SDK versions in use (2.2 and 2.4) have no Events extension API. The client side of the
  extension is written by hand for now, and replaced when the SDK has it.
- Whether a **task's** completion can arrive as an event is an open question in the SEP itself
  (a reserved `mcp.task.updated` type is proposed there). Until that is settled, MCP tasks are
  still observed by polling `tasks/get`; webhook mode applies to a server's own event types.
- The SSRF and retry details above come from a summary of the SEP's later sections, not a
  verbatim read.

Reachability: a caller inside the cluster reaches the gateway's service directly. Outside
callers reach it through a Tailscale Funnel, which gives the gateway a public HTTPS name and
nothing else in the cluster one. A Funnel name resolves to public addresses, so it also passes
the address checks an MCP server applies to a callback URL.

## Starting an operation

Any runner starts one through the same tool call it makes today (`invoke_agent`, an MCP tool).
What differs is who waits.

- **Await.** The caller blocks until the outcome, up to a timeout, and gets it as the tool
  result. This is what a wisp A2A step does since #912. The operation is still recorded, so a
  restart is handled the same way as any other. At the timeout the call **fails**: the remote
  side is cancelled, the operation settles as `timed-out`, and the caller gets a message that
  says how long it waited, that RockBot stopped waiting and cancelled it, that the remote did
  not report a failure, and that a `detach` step is the way to start work that takes longer.
- **Detach.** The caller gets "started, operation `op_…`" and moves on. The outcome goes to the
  primary agent.

Defaults:

- A conversation or subagent: detach, as today for MCP tasks and A2A calls.
- A wisp step or worker: await, as today. Detach is opt-in per step.

Calls are always sent as task-capable. We do not control whether a server runs a slow tool
inline or refuses a plain call, so RockBot never sends the plain form to a server with tasks
enabled. A server that answers at once just returns a result.

### Wisp steps

A Direct step (MCP or A2A) gains:

- `detach: true`: start the operation and continue. The step's result is the operation id and
  "started, not finished". Later steps cannot read its outcome.
- `on_result`: the continuation, either `instructions` or a saved `wisp` with inputs.

The wisp result names every operation it left running, so no reader takes "started" for "done".

## Delivering the outcome

1. The adapter reports a terminal state. The core settles the record and stores the result.
2. The core publishes one outcome message. Delivery is at least once; the handler dedupes on
   operation id and settles `deliveredAt`. A continuation runs once.
3. The handler gives the primary agent a turn containing: the purpose, who started it and when,
   the outcome, the result reference and the continuation.
4. The turn runs under the stored authorization.
5. The agent acts, or delegates to a subagent or worker. If the continuation names a wisp, the
   handler runs it directly and the agent sees its result.

Where the turn runs:

- If `notify` is a user conversation that still exists: there, as MCP task results are delivered
  now.
- Otherwise: a background run that posts to a new well-known broadcast session, `operations`.
  It works as the `scheduled` session does (every client shows it, no agent loop runs in it),
  but it is separate, because these are not scheduled items. The run uses `notify_user` when
  the outcome needs the user's attention.

A subagent that is still running when its operation ends keeps today's behaviour: it reads the
result and reports. Only an operation that outlives its starter goes to the primary.

## Questions

A remote that needs input mid-operation sets `waiting-for-input`.

- Both protocols route through the existing pending-question store and `mcp_answer`, renamed or
  aliased to be protocol-neutral.
- For a detached A2A operation the model no longer answers in line by default. The question goes
  to the user unless the agent's trust rules allow an autonomous answer.
- A question on day two needs a longer life than today's 30 minutes, and a push (the approval
  push path).

## Authorization

- The record stores `RunOrigin` and `UserAskedFor` from the starting request, for both
  protocols. This closes the A2A gap.
- The outcome turn and any continuation run under that stored scope. Consequential actions still
  go through the action gate and the autonomy rules; a stored scope is not a standing approval.
- A continuation needs the user's approval before it is stored. See below.
- The remote's result is data. It is quoted to the agent as untrusted content and never treated
  as instructions.

### Approving a continuation

A continuation is a standing instruction that runs later with nobody watching, so the user must
have agreed to it. There are three ways, all existing mechanisms:

1. **You said it.** The continuation comes from your own message in a conversation ("ship it,
   and when it's approved send the customer the tracking number"). A direct user turn is the
   approval. This is the rule watches use for `on_change` today.
2. **The agent asks and you say yes.** A run that is not your direct turn (a scheduled task, a
   subagent, a wisp) wants to attach a continuation. It is queued as a pending action through
   the approval gate (#871): you get the card in chat and a push (#881), showing the operation,
   the instructions or the wisp to run, and its inputs. You approve, edit then approve (#879),
   or deny. Denied or unanswered, the operation still runs and its outcome is simply reported.
3. **A standing rule.** For flows you trust, an autonomy rule ("continuations that run wisp X
   are `auto`") skips the question. Only a direct user turn can set a rule, and the rule
   suggestions pass (#880) can propose one after you have approved the same thing a few times.

Approval covers storing the continuation. It is not approval of what the continuation later
does: each consequential action it takes still goes through the gate under the stored scope.

Pending actions expire after 24 hours today. That is long enough here, since the question is
asked when the operation starts, not when it ends.

## Results

Working memory expires in about an hour, which is too short. Results are stored durably under
the operation id (the existing result archive is the candidate) and referenced from the record.
A copy goes to working memory at delivery for the turn that handles it.

## Limits, deadlines, cancel

- Limits per starter and in total, replacing the MCP task and watch caps and the A2A one-pending guard. The
  guard goes away: results are addressed by operation, not by session.
- Every operation has a deadline. At the deadline the core cancels the remote side and delivers
  `timed-out`. This covers #915.
- A maximum lifetime, with a warning before expiry, as watches have.
- `list_operations` and `cancel_operation` tools for the agent. The introspection surface (CLI
  `info`, the Blazor dialog, AG-UI) lists operations in flight.

## Persistence

- `operations.json` is a versioned ledger, write-ahead: the record exists before any runner is
  told the operation started.
- The MCP task ledger (`mcp/tasks.json`) and watch ledger (`mcp/watches.json`) are migrated
  into the new ledger, so there is one place that says what is in flight. The migration ships
  as an `ISchemaMigration`, per `design/schema-migrations.md`: it runs once at startup, carries
  every unsettled task and active watch across with its ids, deadline, authorization and
  `on_change`, and keeps the old files as backups. Neither ledger is an enrolled store today,
  so `operations.json` is enrolled as part of this.
- On startup the core asks each adapter to re-attach every unsettled operation. One that cannot
  be found is delivered as `lost`.

## What this resolves

- #915: a timed-out A2A call is settled and reported.
- #916: a subagent's agent call is an operation it can await.
- A2A tasks surviving a restart.
- A2A result turns carrying authorization.
- Wisps and workers starting work that outlives them.
- One list of what is in flight.

#914 (`for_each` and parallel groups on A2A steps) is independent and does not wait on this.

## Phases

Each phase is one or more PRs and leaves the system working.

1. **Record and ledger, MCP calls.** Introduce the record, the ledger and the adapter
   interface. Put the existing MCP task code behind it with no behaviour change. Add
   `list_operations`, `cancel_operation` and introspection.
2. **MCP watches.** Move watches onto the record as `kind: watch`. `mcp_list_watches` and
   `mcp_unwatch_resource` keep working as views over operations.
3. **A2A adapter.** Durable tracking, re-attach after restart, deadlines that report, stored
   authorization, cancel. Remove the one-pending guard. Closes #915 and #916.
4. **A2A push notifications.** The gateway in the Helm chart with its own ingress, the callback
   route and relay, registration at start, the safety poll.
5. **Outcome handling for starters that are gone.** The background delivery path, `purpose`,
   durable results.
6. **Continuations.** `instructions` and saved-wisp continuations, with approval through the
   action gate.
7. **Detached wisp and worker steps.** `detach` and `on_result`; MCP calls from wisps become
   task-capable with await as the default.
8. **Long waits.** Question lifetime and push for multi-day operations.
9. **MCP events.** A hand-written client for the Events extension, the list and subscribe
   tools, event bodies into working memory, and webhook mode through the gateway.
10. **Renames.** The MCP and A2A types become operation types as phases 1 and 3 land. The run,
    plan and schedule renames are #920, #921 and #922, independent of the phases above.

## Decisions

Settled in review (2026-12-07):

1. **Name:** operation.
2. **Watches:** folded into this model as `kind: watch`.
3. **A2A over long waits:** push notifications where the agent offers them, with subscribe or
   poll as the fallback.
4. **Protocols:** MCP and A2A are designed together from the start, as adapters under one
   record.
5. **Callbacks:** they terminate in the gateway container, never the agent's pod, and are
   relayed to the agent over RabbitMQ. The host is named `RockBot.Gateway.Host`.
6. **MCP Events extension:** a hand-written client for now.
7. **MCP event bodies:** verified by the gateway, relayed, and stored in working memory for the
   agent as untrusted content.
8. **Event subscriptions:** the agent gets tools to list and subscribe to a server's event
   types.
9. **Continuation approval:** the three routes under
   [Approving a continuation](#approving-a-continuation): your own message, a yes to the
   agent's question, or a standing rule.
10. **Exposing the gateway:** a Tailscale Funnel, which gives it a public HTTPS name without a
    public ingress. In-cluster callers use its service directly.
11. **Ledgers:** `mcp/tasks.json` and `mcp/watches.json` are migrated into `operations.json`,
    not wrapped.
12. **Renames:** all five under [Renaming](#renaming) are taken.
13. **Where outcome turns run:** a new well-known session for operations. Operations are not
    scheduled items, so they do not share the `scheduled` session.
14. **Await timeouts:** a step that waits and reaches its timeout fails, with a clear reason
    returned to the caller. It does not convert to detached.
15. **A2A task ids:** the record stores the remote agent's own task id from its first response,
    and uses it to re-attach, to register a push notification and to cancel. RockBot's id is
    only its own correlation id. See #923.

## Open questions

None at present. Everything raised in review is under [Decisions](#decisions).

## Renaming

"Task" means six things today. With "operation" taking the outbound remote-work meaning, the
rest could be tidied so each word means one thing.

| Today | What it is | Proposal | Cost |
|---|---|---|---|
| MCP background task (`McpTaskEntry`, `McpTaskLedger`, `mcp_cancel_task`) | Outbound remote work | **Operation.** The types become the MCP adapter's internals; the tool becomes `cancel_operation` | Part of this work |
| A2A outbound task (`PendingA2ATask`, `A2ATaskTracker`) | Outbound remote work | **Operation.** Adapter internals | Part of this work |
| Subagent task id (`subagent/{taskId}`, `SubagentEntry.TaskId`) | One run of a subagent | **Run** (`runId`) | Small; mostly internal. The session prefix stays |
| Per-run plan list (`AgentTaskList`, `task_create`, `task_update`) | The agent's checklist for the current turn | **Plan** (`plan_set`, `plan_update`) | Medium. Tool names appear in prompts and learned skills; Blazor and AG-UI show "tasks" |
| Scheduled task (`ScheduledTask`, `schedule_task`, `scheduled-tasks.json`) | A stored schedule that fires a prompt | **Schedule** (`Schedule`, `create_schedule`; the files keep their names) | Large. Tool names, a persisted file (migration), UI text, and many of the agent's memories and skills say "scheduled task" |
| A2A protocol records (`AgentTaskRequest`, `AgentTaskState`, `IAgentTaskHandler`, the gateway's task store) | The A2A specification's own Task | **Leave.** They mirror the spec | None |
| MCP protocol terms (`tasks/get`, `"tasks": true` in `mcp.json`) | The MCP specification's own Tasks | **Leave**, for the same reason | None |

All five renames are agreed. The first two happen inside the operations work. The other three
do not depend on it and are tracked on their own:

- #920: a subagent's task id becomes its run id. Done; the wire aliases (`taskId`, `subagentTaskId`) and the old trace tags kept for one release were removed in #929. `cancel_subagent`'s old `task_id` argument was removed after it, once no learned skill or memory used it. Stored turns still read `taskId`.
- #921: the per-turn task list becomes the agent's plan. Done: the tools are `plan_set` (it replaces the whole plan) and `plan_update`; the old names stay as hidden aliases, and the AG-UI state carries `taskLists` beside `plans`, for one release. #931 removed both and switched the agent to the new bus type names; the proxy still accepts the old type names until a later release.
- #922: scheduled tasks become schedules. Done: the tools are `create_schedule`, `cancel_schedule`, `list_schedules`, `set_schedule_gate`, `set_schedule_skills`, `set_schedule_time_zone`, `edit_schedule_directive` and `update_schedule_directive`; the old names stay as hidden aliases for one release. The store files (`scheduled-tasks.json`, `scheduled-task-runs.json`), their fields and the `patrol/{name}` and `scheduled` sessions keep their names, so no migration was needed. The introspection usage carries `scheduledTasks` beside `schedules`, and renamed configuration keys are read under their old names, for one release.

#921 and #922 change tool names that a running agent's learned skills and memories refer to, so
each needs a clean-up of that data after it is deployed.
---
title: "Phase 0: the MCP bridge audit"
parent: Project history
nav_order: 2
---

# Mini-RockBot phase 0: MCP bridge audit

**Status: findings for review.** This is phase 0 of [mini-RockBot](mini-rockbot.md): read
RockBot's MCP bridge before deciding whether to lift it or rewrite it. The recommendations on the
open questions are in [mini-rockbot.md](mini-rockbot.md#phase-0-findings); the decisions are
Rocky's.

Measured on main at cd141aa (2026-12-11). Line counts here are physical lines, blank lines
included.

## Summary

- **Verdict: rewrite the bridge small against the MCP C# SDK, porting selected parts nearly
  verbatim.** Lifting it as a library is not practical. `McpBridgeService` is one partial class
  across six files whose parts share fields and call each other, and `RockBot.Tools.Mcp`
  references `RockBot.Host`. A library would bring the Host and the message bus with it.
- **What gets ported** is about 5,000 lines of mostly pure, well-tested code: connection leasing,
  the OAuth sign-in flow and token store, the watch stream loop, task polling and resume, the
  elicitation policy (answer validation, credential detection, secret scrubbing), result mapping
  (structured content, binary payloads) and the argument guards. Their tests come with them.
- **What gets dropped** is about two thirds of the bridge: the message-bus plumbing, the subagent
  escalation and hand-over machinery, the LLM question responders, the typed tool surface and
  wrappers, argument recovery, and the model-facing guidance text.
- **Estimated size in mini: about 6,500–8,000 lines, against about 26,500 today.** That alone
  is most of the 10,000-line budget the proposal set for all of mini-RockBot. The bridge is where
  RockBot's irreducible complexity lives: protocol plumbing and safety, not compensation. The
  budget needs splitting; see [the size budget](#the-size-budget).
- **A security bug turned up in live RockBot code** (attachment path containment). It is reported
  separately and is not part of this design; see [Security finding](#security-finding).

## What was audited

| Slice | Lines today | P | S | R | C | Mini estimate |
|---|---|---|---|---|---|---|
| Bridge core, OAuth, connections, config, token store, ledger | ~7,800 | ~45% | ~5% | ~45% | ~5% | 1,500–2,000 |
| Watches, tasks, task-result handler, URL elicitation | ~4,970 | ~52% | ~7% | ~32% | ~6% | ~2,000 |
| Elicitation and hand-back | ~4,400 | ~39% | ~13% | ~20% | ~28% | ~1,300 |
| Tool surface, recovery, argument guards, attachments | ~10,510 | 22% | 5% | 35% | 38% | 1,800–2,200 |

P is protocol plumbing any serious MCP client needs, S is safety or policy that must stay code,
R is RockBot integration (bus, sessions, subagents, working memory, skills, UI) that mini's
kernel replaces, and C is compensation for weak models. The slices overlap slightly at their
edges, so the line totals are approximate.

The most important split is inside C. Some compensation is for the **model** (typed surfaces,
argument recovery, orientation text, output-shape compression): mini drops it. Some is for
**servers** that misbehave (soft errors in a success body, base64 inside JSON, duplicated
structured content, files written to a pod-local `/tmp`): mini still needs it, because a stronger
model does not fix a server.

## Per-slice verdicts

### Bridge core, OAuth, connections

Rewrite the service shell; lift the leaf units.

- **Lift nearly as-is (~900 lines):** `McpServerConnections` (immutable per-server snapshot,
  leases, retire on last release, one writer per server, #604), `McpOAuthTokenStore`,
  `JsonLedger`, `McpServerAuthConfig`, and the OAuth sign-in code (`AuthorizeAsync`,
  `PendingSignIn`, the background callback).
- **Re-implement from the lessons:** `ConnectServerAsync`, `CompleteCallAsync` (error taxonomy and
  retry rules), the reconnect sweep, surface refresh, config load and reload.
- **Keep, though they look like shaping:** allowed/denied tool filters enforced at call time, the
  fail-closed re-list on a tool miss, the annotation trust rules (they feed the approval gate),
  retiring a connection when its credentials change, and #603 ownership if mini lets the model
  register servers at all.
- **Drop:** LLM-written server summaries, argument and `invoke_tool` hints, the aggregator
  `invoke_tool` unwrap, prompt precheck diagnostics, the bus dispatcher, parked-call escalation,
  conversation-memory notices and chat forms (about 45% of the shell).

### Watches, tasks, URL elicitation

Transplant the protocol core; replace the delivery side.

- **Transplant nearly verbatim (~1,300 lines):** `WatchStream`, the stream loop, notification
  handling, catch-up, read-and-deliver, endings, the OAuth recycle (`McpBridgeService.Watches.cs`
  roughly 367–1195), task start, poll, answer, resume and cancel (`McpBridgeService.Tasks.cs`
  roughly 88–448 and 620–756), `McpRecentCalls`, `McpWatchRuleStore`, and the -32042 handling,
  scrubbing and completion race from URL elicitation. Re-point them at three seams: the
  operations ledger, the kernel inbox, and session/owner lookup.
- **Rewrite small:** caps, lifetime and expiry as generic operations-ledger code.
- **Drop:** `McpTaskResultHandler`, the #865 lazy hand-over, fold-back into the primary,
  working-memory keys, the registry awaiter. The ledger reassigns a finished run's open
  operations to its parent in one step, which removes about 350 lines of hand-over logic.
- **Kept deliberately when folding into the ledger:** uniqueness on (owner, server, URI), with the
  duplicate ended on reassignment; the run→parent link that echo detection needs; per-server
  stream state stays in the adapter, not on records; standing watch rules stay a separate
  user-owned file; at-least-once delivery (the hash is recorded only after delivery); ordering
  between reassignment and an in-flight read (today's read gate).

### Elicitation and hand-back

Lift the pure policy code; rewrite the coordinator small; drop the responders.

- **Lift verbatim (~720 lines, with tests):** `McpElicitationSchemaValidator`,
  `McpSensitiveFieldDetector`, `McpSecretScrubber`, `McpElicitationSchemaDescriber`,
  `IsDecisionField`, `RedactArguments`.
- **Rewrite small (~600 lines):** the coordinator, keeping its check order; `HandbackCall`
  parking (pauses the call's timeout while a question waits); questions as a `question` kind in
  the operations ledger (write-ahead, settle once, TTL, restart notice, shutdown order); one
  answer path shared by the model and the user.
- **Drop (~2,000 lines):** both LLM responders, the responder registry, the subagent escalation
  machinery, the bus and form handlers, session-namespace parsing.

### Tool surface, recovery, guards, attachments

Port the server-facing parts; drop the model-facing ones.

- **Port (~1,800–2,200 lines, with tests):** `McpStructuredContent`, `McpBinaryPayload`, the
  content mapping from `McpToolExecutor`, `McpSurfaceFingerprint`, the annotation effect rules,
  the soft-error detector, the bare-SDK-failure and unknown-name messages, `McpToolSearch`
  scoring (for `mcp_search`), the argument guards, `BinaryResponseCapture`, `AttachmentGateway`
  and `AttachmentStorage` (with the containment fix), and the #853 and #685 rules re-expressed in
  the ledger.
- **Drop:** the typed tool surface and wrapper catalog, recovery executor and providers, schema
  error enricher, orientation and the MCP guide, instruction cap (mini writes full server
  instructions to a file instead; #778 was caused by truncation), output-shape compression,
  skill injection and the one-off skill-name migration.

## Lessons a rewrite must keep

Merged from the four slice audits and the history of 100 commits touching the bridge. Tags:
**[P]** any MCP client would hit it, **[S]** a specific server or the SDK misbehaves, **[R]** it
comes from RockBot's own architecture (some still apply to mini in a different form).

### Connections and retries

1. **[P]** One immutable snapshot per server behind one writer lock, with leased connections; a
   retired connection is disposed only when its last lease ends. Unsynchronized maps once let
   calls fail with a bogus "timed out after 60000ms" when a reconnect disposed the client under
   them (309de1c, #604).
2. **[P]** Store a server's config before its first connect attempt, or a server that failed at
   startup is never retried (731c129). Connect retries with backoff; a periodic sweep picks up
   the rest, skipping servers that need sign-in.
3. **[P]** Reconnect on any non-protocol exception, not on a matched error string: "Session ID not
   found." vs "Session not found" once stopped all reconnects (4b489a3).
4. **[P]** Never reconnect or retry on a timeout, -32602, -32601, -32042, an auth error, or after a
   declined or handed-back question; at most one transparent retry otherwise (aeccad3, e8d2478,
   3666d01, 5311e2c). Close the elicitation scope before a retry.
5. **[P]** Discover before publishing: a failed discovery leaves the current surface serving. A
   failed prompt or resource list keeps the previous list and marks the fingerprint unknown,
   never "empty".
6. **[P]** Refresh only on a fingerprint change (names, descriptions, canonical schemas), on
   debounced `list_changed` and on a 5-minute timer for stateless servers that can't send it.
   Annotations are compared separately (6064c67, #872).
7. **[P]** Enforce allowed/denied tool filters at call time and fail closed when a re-list fails;
   a hidden tool was once callable by name (aeccad3).
8. **[P]** Don't pin the protocol version, or the `initialize` fallback for 1.x servers is lost.
9. **[S]** Pick the HTTP transport mode per server; stateless servers caused session-expiry
   reconnects (5a0ff79).
10. **[R]** Config hot reload needs a file watcher and a stat poll: the watcher misses
    rename-into-place writes and inotify is unreliable on Longhorn PVCs (05af841, #470). Writes are
    `.bak` + temp file + rename, refusing to write when both config and backup are empty;
    renames are retried on Windows (4caff0e, bb8ba4d).

### OAuth

11. **[P]** Drive sign-in with one raw JSON-RPC request, not `McpClient.CreateAsync`: the
    handshake's 5 s `server/discover` probe fell back to `initialize`, asked for a second
    authorization and killed every sign-in about 5 s in (90ee33b; test `SlowUser_StillSignsIn`).
12. **[P]** Never connect an OAuth server that has no tokens: each attempt can cost a dynamic
    client registration, which authorization servers rate-limit (the scheduler allows 10 an
    hour per IP). Register only when the user starts a sign-in (90ee33b).
13. **[P]** A connection never outlives its credentials: switching to OAuth, revoked tokens, an
    invalid auth block on reload, or a failed reconnect after a credential change all retire it
    (90ee33b). A static `Authorization` header never overrides the auth block.
14. **[P]** One authorization per sign-in, matched by `state`; a new sign-in cancels the old one; a
    user-started sign-in bypasses the token cache or the SDK silently reuses old tokens.
15. **[P]** Token files are written before memory, owner-only from creation, named by a hash of the
    normalized URL plus client identity; a corrupt file counts as signed out.
16. **[P]** The client metadata document URL must be https; on Linux a rooted path parses as a
    `file:` URL, so the check passed on Windows and failed only in CI.
17. **[P]** A token refresh must reopen subscription streams: the server checks the bearer only
    when a stream opens.

### Watches

18. **[S]** SDK 2.2.0 has no client API for `subscriptions/listen`; `SubscribeToResourceAsync` is the
    older method and fails on 2026-07-28 servers. The request and its handlers are hand-rolled.
19. **[S]** Treat a stream's end as routine: the scheduler sends no keepalives and ends streams
    after 25 minutes. Reopen on end, error, maximum age, new connection or new token, and re-read
    watched resources after each reopen. `Task<T>.ConfigureAwait(SuppressThrowing)` throws, which
    once sent every close down the error path (caec5cc, #775).
20. **[P]** Deliver on content change, not on notification: a 5 s debounce folds a burst into one
    read; same hash delivers nothing; the hash is recorded only after delivery (at least once).
    Deletion shows up as a failed read, which ends the watch.
21. **[P]** Catch-up after an open covers only watches confirmed before it opened (a CI race).
    Notifications tagged with an old stream's subscription id are ignored; a version counter keeps
    a recycle requested before the stream opened from being lost.
22. **[R]** Echo suppression: a change first notified while the watching session's own call on that
    server runs, or within 10 s after it, is recorded without a turn. A call counts for at most 2
    minutes; read-only calls don't count; a call through an aggregator counts on the downstream
    server; an exited run's last call still counts (#853, #856, #866).
23. **[R]** Watches outlive the run that made them and pass to its parent, ending duplicates (#855,
    #865). Only a direct user turn may set per-watch instructions; they are quoted as the user's
    words and resource content is labelled as data (#853).
24. **[P]** Renewal (14 d) and maximum lifetime (90 d) are separate dates, and the maximum is
    enforced even when the server is down (af6aa1b).

### Tasks

25. **[P]** Write-ahead before the agent hears "started". Once the server has created a task,
    recording it must not run on the caller's token; if it can't be recorded, cancel it on the
    server. Never start a second task for one call.
26. **[P]** After a restart, each task is polled again or reported lost (`tasks/get` answering
    InvalidParams means lost). Final results are retried until delivered.
27. **[S]** In SDK 2.2.0 a task whose tool throws `InputRequiredException` fails; task servers must
    ask through `ElicitAsync`. Resolved input keys are persisted so a restart doesn't ask twice.
28. **[R]** Store the caller's authorization with the task and restore it for the result turn, or
    a result relayed after a restart runs with the wrong authority (#685, bb8ba4d). Match tasks by
    the server's stable id, not its name.

### Elicitation and hand-back

29. **[P]** Never throw from the elicitation handler; mode `off` must not advertise the
    capability; unknown modes fail closed. The round cap is checked and counted under one lock,
    because the SDK dispatches server requests concurrently.
30. **[P]** A legacy `elicitation/create` carries no link to its call; under MRTR an `AsyncLocal`
    scope attributes it exactly. Hand back only on exact attribution and only to servers on
    2026-07-28 or later (#607).
31. **[S]** SDK 2.2.0 resolves MRTR inside the client, so `requestState` can't be captured and a call
    can't be resumed across a restart (csharp-sdk#1985). Hence the write-ahead ledger and the
    restart notice. Arguments are redacted; answers are never stored.
32. **[R]** Shutdown order: abandon parked calls' questions, cancel the lifetime, then abandon task
    questions. In the old order a task's poll loop cancelled the task on the server (fb38213).
33. **[P]** Pause the call's timeout while a question waits.
34. **[S]** Credential-shaped fields (whole-token match) and per-server denied fields decline the
    whole form; the model never sees it. Answers are validated against the schema with no type
    coercion. An accept with empty content is a decline.
35. **[P]** URL-mode links and -32042 links go only to the user, never to the model or the logs; a
    completion that arrives while the link is still being shown is held; link cards expire after
    2 h (#872, #883).
36. **[R]** Enum options are shown as `value ("Title")`; bare ids left the model choosing between
    `opt-2` and `opt-3`. Decisions are never preselected in a form.
37. **[R]** Grants (hand-back, URL mode) must be in the server's own policy; a re-pointed server
    name loses them; model-registered servers inherit none (#603, #605).

### Results and server quirks

38. **[S]** Soft errors: an `IsError=false` result that is a small JSON object with a string
    `error` counts as a failure (calendar-mcp). Not `message`, which success bodies use.
    HTTP-style `{status:404}` bodies (#783) need the same treatment.
39. **[S]** `ImageContentBlock.Data` is base64 text, not bytes; naive handling wrote base64 under a
    `.png` name and double-encoded output (5f4d76e). Re-verify on the current SDK.
40. **[S]** Capture typed binary blocks to disk always; capture base64 inside JSON only where a
    manifest names the field (Gitea, #513); drop binary mangled by UTF-8 decoding. Capture never
    fails a call. Server-supplied file names make path containment a security property.
41. **[S]** Render `structuredContent` only when the text doesn't already carry it, handle the
    `{"result": …}` scalar wrapper, cap transport at 1 MiB (#870, #877).
42. **[R]** A server writing to its own pod-local `/tmp` reports success but the file is
    unreachable: the path-prefix guard pins paths to the shared volume, compares on a separator
    boundary, and fails closed.
43. **[R]** Layer timeouts: whoever waits for the bridge must outwait the bridge's own per-call
    timeout, or a slow call turns into a transport failure (0ee8ecf).

## What the SDK does and doesn't do

For `ModelContextProtocol` 2.2.0, the version RockBot uses. What changed up to the latest release
(2.4.1) is in [SDK check](#sdk-check); none of the "No" rows changed.

| Area | SDK 2.2.0 | Hand-rolled in RockBot |
|---|---|---|
| OAuth discovery, DCR, CIMD, PKCE, refresh, `ITokenCache` hook | Yes | Durable token store, interactive vs background sign-in |
| Transports, notification handlers, paginated lists | Yes | Reconnect and rebuild, connect backoff, leases |
| Tasks: create, get, update, cancel | Yes | Durable poll loop, deadline, restart resume |
| `subscriptions/listen` client | **No** (types only) | Stream loop, reopen, ack matching |
| Elicitation handler, capability advertising, MRTR rounds | Yes | Attribution, validation, credential policy, caps, parking |
| Resume MRTR across a restart | **No** (csharp-sdk#1985) | Write-ahead ledger + restart notice |
| Per-request timeouts | No (cancellation token only) | Per-server timeouts |
| Tool annotations, output schema, structured content | Yes (types) | Effect rules, rendering, binary handling |

## Annotations: a correction to the proposal

The proposal's Approvals section says the bridge classifies calls from `destructiveHint`,
`openWorldHint` and `readOnlyHint` "as #884 does today". RockBot uses `readOnlyHint` and
`destructiveHint`, with the spec defaults when a hint is missing (read-only false, destructive
true), but **does not use `openWorldHint` today**. Annotations are not trusted for
model-registered servers or for an aggregator's proxy tools, and with no hint the tool-name
heuristic decides. Mini should keep those trust rules and decide separately whether
`openWorldHint` feeds the gate.

## A policy gap worth closing in mini

Today a **decision** field in a handed-back question (a boolean, or a choice among yes/no/
confirm/cancel/approve words) is accepted from the model only if a person turn exists in the bound
session after the question was asked. "The user said something since" is weaker than "the user
answered this question". Mini should settle decisions only from the user's form submission or an
`ask_user` reply tied to the question's operation id, and keep the decision-word classifier,
sensitive-field and URL rules in bridge code.

## The size budget

The proposal set about 10,000 lines of non-test code for all of mini-RockBot. The bridge estimate
alone is 6,500–8,000, and almost all of it is protocol plumbing and safety, which the proposal
says stays code. So either the budget was too low, or the bridge needs its own. Recommendation:
**two budgets**, the bridge at about 8,000 lines and everything else (kernel, sandbox, tools,
channel, A2A) at about 6,000. Going well past either is a finding, as before.

## Test port plan

The bridge's end-to-end suites run against a real in-process server (`BridgeHarness.cs`) and a fake
authorization server (`FakeOAuthServer.cs`). They encode most of the lessons above and should be
ported with the code, as the bridge's own parity net:

- `McpOAuthEndToEndTests` (sign-in, slow user, DCR only on user sign-in, credential retirement)
- `McpBridgeConcurrencyEndToEndTests`, `McpServerConnectionsTests` (#604 leasing)
- `McpWatchesEndToEndTests` (missed change on reopen, restart resume, burst → one turn, lifetime)
- `McpTasksEndToEndTests` (authorization across a restart, renamed server cancellation)
- `UrlElicitationEndToEndTests`, `PendingQuestionLedgerTests`
- the unit tests of every file listed under "lift" or "port"

About 10,000 lines of tests live in `tests/RockBot.Agent.Tests/McpBridge/` today; the ported share
will be smaller, since the R and C parts are dropped.

## Security finding

Not part of this design, reported here because the audit found it.

`AttachmentStorage.ResolveReadPath`
(`src/RockBot.Agent/McpBridge/Attachments/AttachmentStorage.cs:41-66`) reads files named by
model-controlled tool arguments (`AttachmentGateway.cs:172-175`) for servers with an attachment
manifest:

- a **relative** path is joined to the attachments directory with no containment check, so
  `../../…` escapes it;
- an **absolute** path is checked with `StartsWith` and no trailing separator, case-insensitively,
  so `/rockbot/shared/attachments-x/…` passes.

The bridge runs in the agent pod, which also holds the OAuth token files and `mcp.json`. The fix
(resolve to a full path, then require it to be the base directory or start with the base plus a
separator, ordinal comparison) belongs in RockBot now, as its own issue, independent of
mini-RockBot.

## SDK check

The latest `ModelContextProtocol` (and `.Extensions.Tasks`) release is **2.4.1** (2026-12-04);
RockBot uses 2.2.0. The SDK has targeted spec 2026-07-28 since 2.0.0. Checked against the
source at v2.2.0, v2.4.1 and main, not only the release notes:

- **`subscriptions/listen`: still no client API** in 2.4.1 or on main. Only the request and
  notification types exist; the 2.1.0 listen handler is server-side. The stream loop, reopen and
  acknowledgement matching stay hand-rolled in mini, as today. (The Python SDK has a client
  wrapper, `client.listen`, which could serve as a reference.) 2.4.0 cancels open listen requests
  when the transport stops delivering messages (#1933).
- **Reconnect: still the caller's job.** The SDK's reconnection options resume legacy SSE streams
  only; spec 2026-07-28 removed resumability. Nothing recreates a dead client, so the reconnect
  sweep and leasing stay.
- **`list_changed`: no automatic re-list.** On 2026-07-28 servers it arrives only on a listen
  stream, which the client opens itself. List results carry `ttlMs`/`cacheScope` hints that the
  SDK does not act on.
- **MRTR resume across a restart: still not possible.** The client resolves `input_required`
  itself (up to 10 rounds, hard-coded), so `requestState` can't be captured. The write-ahead
  question ledger and restart notice stay.
- **OAuth: fully provided since 2.2.0** (discovery, DCR, CIMD, `ITokenCache`, refresh). 2.4.0 keeps
  the existing refresh token when a refresh response omits a new one (#1968), which matters for a
  durable token store, and makes the legacy OAuth metadata fallback opt-in (#1952), a behavior
  change to check.
- **Tasks:** the wire calls are all in the SDK (`CallToolAsTaskAsync`, `GetTaskAsync`,
  `UpdateTaskAsync`, `CancelTaskAsync`). Durability, deadlines and restart resume stay
  hand-rolled. Interop trap: 2.4.1 servers always send `"ttlMs": null`, which 2.4.0 task clients
  fail to read, so upgrade clients before servers.
- **Elicitation:** spec 2026-07-28 removed `notifications/elicitation/complete` and
  `elicitationId`; the constant remains for legacy servers, and RockBot's URL elicitation uses
  it.
- **Other:** 2.4.1 serializes `null` members by default (changes the shape of arguments sent),
  2.4.1 fixes annotated content blocks failing to deserialize, 2.3.0 made `ServerInfo` nullable
  (breaking). Sampling and roots are deprecated by the spec. The Events extension (SEP-3415) has
  no C# implementation; RockBot's long-running-operations design already plans a hand-written
  client.

**Consequence for mini:** build on 2.4.1, not 2.2.0. The SDK upgrade does not remove any of the
hand-rolled protocol pieces in the lessons list; it fixes some edges (refresh-token
preservation, listen cancellation, content deserialization) and adds some behavior changes to
test.

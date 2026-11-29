# MCP Elicitation Hand-back

**Status:** Implemented (v0.16.11). Remaining part of #602; builds on MCP elicitation (#593), the
`conversation` responder (#605) and MCP C# SDK 2.x (#607). Re-validated on 2026-10-08 against the
bridge as the MCP gateway series (#618) left it: leased server snapshots (#604), operator-owned
entries (#603) and the typed-tool modes (#613).

## Problem

Today a server's mid-call question is answered **in-band**, inside the tool call, by a responder
that runs beside the calling agent:

- `llm` answers from the call's own arguments.
- `conversation` answers choice fields from the recent conversation.

Neither can do what the question often needs: let the **calling agent** answer from everything
it knows, or **ask the user** and wait for the reply. Anything they can't settle is declined, and
the agent learns about it only from the note on a failed or partial result. It then has to call
the tool again from scratch, if the answer has anywhere to go on a retry at all.

AdvisorCouncil makes this concrete (`design/advisor-council-mcp.md`). Risk appetite and
priorities usually aren't in the conversation. Every such question costs a round trip: the
council declines or returns early, the agent asks the user, then calls the council again.

## Goal

Hand the question to the calling agent's own loop. The tool call returns at once with the
question. The agent answers it, from its context or by asking the user, possibly many turns
later. The original call then resumes where it stopped.

## What the SDK allows: park, don't capture

Resuming later needs the server's `InputRequiredResult` (its questions plus `requestState`),
which the bridge could store and re-issue with `inputResponses`. **MCP C# SDK 2.2.0 doesn't
expose it.** It resolves MRTR inside the client's request pipeline on every path. A probe
against a real 2.2.0 server showed that `CallToolAsync`, `CallToolAsync(CallToolRequestParams)`
and the raw `McpSession.SendRequestAsync(JsonRpcRequest)` all call `ElicitationHandler` and
return the *resumed* result. None of them returns the `InputRequiredResult`. As of 2026-11-01,
2.3.0 and upstream `main` are unchanged; see open question 1.

So the bridge **parks** the call instead:

- The original `CallToolAsync` keeps running in the background.
- The elicitation handler awaits the agent's answer rather than producing one.
- The bridge replies to the agent with the question.
- When the agent answers, the handler returns that answer, and the SDK retries the call as
  usual.

Under MRTR this is cheap, because **the server holds nothing while the question waits**: it
returned `InputRequiredResult` and forgot the call. Only the bridge holds a pending task.

Consequence: the parked call lives in the bridge's memory. A restart of the agent process (the
bridge runs inside it) loses it. What does *not* get lost is the knowledge that it was pending.
Every hand-back is written to a durable **pending ledger** before the agent sees the question,
with enough context about the original call for a freshly restarted agent to understand what
failed. On startup the bridge turns every still-pending entry into an **interruption notice** to
its session. (See "Pending ledger and restart recovery".) If a later SDK exposes the
`InputRequiredResult` (worth asking upstream), the ledger could also hold the server's
`requestState`, and an interrupted call could be resumed rather than redone.

## Flow

```
agent ──tool call──► bridge: start CallToolAsync in the background (parked task T)
                        │
       server ◄─────────┘  tools/call
       server ──InputRequiredResult──► SDK ──ElicitationHandler──► coordinator
                                                                     │ hand-back mode
                                                                     ▼
                                          PendingQuestion { id, session, question, TCS }
                        ┌── signal ─────────────────────────────────┘
agent ◄──tool result── bridge: "the server asks …; answer with mcp_answer(question_id, …)"
  │   (the agent answers now, or asks the user and ends its turn)
  │
agent ──mcp_answer(question_id, answers)──► bridge: validate → complete TCS
                                            SDK retries tools/call with inputResponses
       server ──result──► T completes ──► mcp_answer's result is the tool's result
                    (or another question → another hand-back, bounded by maxPerCall)
```

The invoke path waits for whichever comes first: T completing (no question, so a normal
result) or a hand-back signal (reply with the question). `mcp_answer` does the same after
completing the TCS, so a server that asks again produces another hand-back, not a hang.

### Where the parked call runs

The bridge's `tool.invoke` and `mcp.manage` subscriptions dispatch one message at a time. A
handler that waited on a parked call would hold up every other MCP call, and every management
request, for as long as the question waits. So:

- **The invoke handler returns once the hand-back is published.** It acks the message, and a
  detached *parked call* owns the rest: the server lease, the elicitation scope, T, and the
  result mapping (attachment rewrite, binary capture, elicitation note) that runs when T
  completes. It runs on the bridge's lifetime, not the message's.
- **`mcp_answer` works the same way.** The management handler validates the answer, completes
  the TCS and returns. The parked call publishes the outcome (the result, or the next hand-back)
  to that `mcp_answer`'s reply topic and correlation id.
- **The lease stays with the parked call.** A reconnect retires the old connection without
  disposing it under the call (#604), so the resumed retry still has its client.
- **Removing a server cancels its parked calls.** This covers unregistering it, a config
  reload that drops it, and one that changes its elicitation policy. Each question is resolved
  as "server removed", which a late `mcp_answer` is told.
- **A failure after a hand-back is not retried transparently.** The bridge's usual
  reconnect-and-retry would redo the call and ask the same question again, the same reasoning
  as for a failure after a declined question.

## Policy

Hand-back is a new elicitation mode, `"mode": "handback"`, set in a **server's own policy**.
Like the `conversation` responder, it's refused in `McpBridge:DefaultElicitation`. The server's
question goes into the agent's context, and the agent's answer goes to the server, so it isn't
extended by default to servers the model registered itself.

Everything the coordinator already does still runs first, in-band:

- **Credential-shaped fields, denied fields and unreadable forms:** declined. The agent is never
  asked for a secret.
- **url mode:** never handed back. With `"url": true` in the server's policy the link goes to the
  user (see "url mode" below); otherwise it is declined.
- **Configured `defaults` that settle the whole form:** answered, with no hand-back.
- **`maxPerCall`:** bounds the rounds, as before.

What reaches the agent is a question the operator wants the agent to own.

**Older servers.** Hand-back is only used when the server negotiated 2026-07-28 or later
(`McpProtocolVersions.IsJuly2026OrLaterProtocolVersion`). A legacy `elicitation/create` holds
the server's request open for as long as the question waits, so for those servers hand-back mode
behaves like `auto`, using the server's responder.

**Callers that can't answer.** Only a run that has `mcp_answer` can take a hand-back:
- Wisps make their calls under their parent's session id but have no `mcp_answer`.
- Workers and scheduled runs don't have it: their tool profiles leave it out.

**Subagents** do take hand-backs. A subagent is a full agent loop on a task, and it knows its
task's context far better than a responder that sees only the call's arguments. It can't ask
the user itself, so what it can't settle, decisions included, it **escalates** (#659):
`mcp_answer(question_id, escalate: true)`.

- **Binding moves, explicitly.** The bridge resolves the subagent's primary session
  (`ISubagentSessionResolver`) and re-binds the question to it, in memory and in the ledger
  entry (`sessionId` becomes the primary, `escalatedFrom` records the subagent). From then on
  only the primary session can answer it; the subagent can't, and can't escalate it again.
  Only a `subagent/…` session may escalate, and only to a user conversation; a background
  task's question can't be escalated.
- **The primary is told.** The user sees the question as a form where their chat can show one,
  and the primary agent gets it as a new turn: an `McpTaskResult` of kind `escalated-question`,
  delivered like a background task's question, with the text in working memory at
  `{primary}/mcp-escalated/{questionId}`. The primary asks the user and answers with
  `mcp_answer` as for any question.
- **The decision rule holds.** A decision needs a person turn in the **primary** session after
  the escalation (`PendingQuestion.AskedAt`), not merely after the hand-back.
- **The subagent waits.** The escalating `mcp_answer` gets no reply until the call resumes; its
  reply is then the call's outcome, as for any answer (the result, or the server's next
  question, which the subagent may answer or escalate in turn). The primary's own answer then
  only hears that it was sent and the result goes back to the subagent (`TaskContinues`).
- **Unless it stops waiting.** The wait is bounded by the run (its timeout and iteration budget)
  and by the proxy's response timeout. When the executor's wait ends without a reply, it sends
  `McpDetachEscalationRequest`; when the run ends, the session-end release does the same for
  everything the subagent escalated. A detached escalation's outcome goes to the primary: as the
  reply to its own `mcp_answer` if it answers after the detach, or folded back as an
  `escalated-result` turn if the result arrives later, like a late A2A reply. A server that asks
  again after the subagent is gone has that question bound to the primary too.
- **Releasing questions at run end.** When its run ends, `SubagentRunner` notifies
  `ISessionEndListener`s. The MCP listener sends `McpReleaseSessionQuestionsRequest`, and the
  bridge cancels any question still bound to that session rather than leaving its call parked
  until the TTL. An escalated question is bound to the primary, so it survives; only its
  escalation is detached.
- **If the question closes first** (it expires, or its server is removed) while the subagent
  still waits, the subagent is told so it can finish without it.
- **What can't be escalated** (no user conversation above it, or the primary's per-session cap
  is full) is refused, and the subagent declines and says in its result what the server asked.

A small race remains: a subagent whose wait times out in the same instant the result is
published loses that result (it went to a waiter that had just left). The call itself completed.

The run says so explicitly:
- `AgentLoopRunner` marks a run whose tool list includes `mcp_answer`.
- `McpManagementExecutor` adds an `rb-mcp-handback` header to that run's MCP calls.
- The coordinator hands back only for a call carrying the header. Any other caller gets the
  server's responder, just as an older server does.

A server in hand-back mode can name a `responder` for exactly these fallbacks.

## What the agent sees

The original tool call returns a normal (non-error) result:

```
[rockbot] The MCP server "research" needs input before it can finish research(...):
  "Which Mercury do you mean?"
  Fields: meaning (one of: planet, element, band, required)
Answer with mcp_answer(question_id: "q_7f3c…", answers: {"meaning": "..."}), or
mcp_answer(question_id: "q_7f3c…", decline: true). If you don't know, ask the user first;
the question stays open for 30 minutes.
```

- **The question text is untrusted server content.** Field names, the message and option values
  are flattened, as in `McpElicitationNote`.
- **`question_id` is a random, unguessable id.** The server's `requestState` never reaches the
  model.
- **A client that can render a form also gets the question as one** (phase 5, below). The tool
  result then tells the agent the user sees it, so it points to the form instead of asking.

## The question as a form

A tool result goes to the model, not the UI, so the form has its own path to the chat.

**Shown when:**
- the call came from a user conversation (not a subagent),
- and the session's client advertises `ClientCapabilities.InteractiveForms` (Blazor does, the CLI
  doesn't).

**Out.** In `PublishHandbackAsync`, for every round, the bridge publishes an unsolicited
`AgentReply` to `user.response.{agent}` before the tool result:
- `ContentType` is `application/vnd.rockbot.mcp-question+json`.
- `StructuredData` is an `McpQuestionForm`, mapped from the in-memory `ElicitRequestParams`: the
  message, and each field's kind, title, description, required flag, decision flag, options and
  limits.
- `Content` is a plain-text rendering, for clients that can't show the form.
- Server text is flattened and capped on the way. The client still renders it as text, never as
  markup. A decision field never carries a default, so nothing is preselected for the user.

**What the agent reads.** The tool result says the user sees a form. The agent tells them briefly,
doesn't ask in prose, and doesn't answer decisions. It may still answer non-decision fields with
`mcp_answer` if it knows them, or if the user answers in chat. Whichever answer comes first wins.

**Back.** Submitting publishes an `McpQuestionAnswer` on `user.mcp.answer.{agent}`.
`McpQuestionAnswerHandler`:
1. records it as the user's own turn, before anything else;
2. hands it to the bridge through `IMcpQuestionAnswerer`, as an `McpAnswerQuestionRequest` with
   `FromUser`. Every check runs as for `mcp_answer`: same session, the schema, one-shot, and
   decisions only after a person turn, which step 1 just recorded;
3. on a refusal, sends the form an `McpQuestionStatus`: `rejected` if the answer can be corrected,
   `unavailable` if the question is gone. No agent turn runs;
4. otherwise, waits for the work slot without cancelling the turn that showed the form, then adds
   the resumed result as a synthetic turn (from `mcp-bridge`, as untrusted tool output), runs the
   agent loop, and publishes its reply. If the result is the server's next question, the bridge
   has already shown its form.

**Closing.** When a shown question settles, the store's settle callback has the bridge publish an
`McpQuestionStatus` to the chat. The states are answered or declined (by `user` or `agent`),
expired and cancelled. After a restart, `interrupted` is sent with the notice. The chat also
closes a form locally once its `ExpiresAt` passes. A form that's still open survives a page
reload, because the chat keeps it while the transcript is rebuilt.

**Testing it live.** `src/McpServer.ElicitationFixture` asks one question shape per tool. Its
README has the `mcp.json` entry.

## `mcp_answer`

A new management tool alongside `mcp_invoke_tool`:

| Argument | Type | |
|---|---|---|
| `question_id` | string, required | From the hand-back. |
| `answers` | object | Field values, keyed by the server's field names. |
| `decline` | bool | Refuse the question; the server continues without the value. |
| `escalate` | bool | Subagents only: pass the question to the user through the primary agent (see "Subagents"). |

The bridge checks the following, and any failure is a tool error the agent can act on, not a
decline sent to the server:

1. **The question exists, is still pending, and hasn't expired.** Otherwise the error says which:
   "expired", "already answered", or "interrupted by a restart". The last one carries the same
   call context as the interruption notice, from the ledger.
2. **Same session.** `ToolInvokeRequest.SessionId` of the `mcp_answer` call equals the session
   that made the original call. A question can't be answered from another conversation, a
   subagent or a scheduled task.
3. **Schema.** `McpElicitationSchemaValidator` against the server's own schema, with no
   coercion, as for every other answer.
4. **Decision fields need the user.** A boolean or yes/no choice (the coordinator's decision
   fields) is only accepted if a **user turn** was recorded in the session's conversation memory
   *after* the question was handed back (or, for an escalated question, after the escalation). The agent can't confirm "overwrite 12 rows?" on its own;
   it has to put the question to the user, and the user has to answer. Other fields need no
   user turn: the agent may answer them from its context, just as it chooses tool arguments.
5. **One-shot.** A question is answered once. A second `mcp_answer` gets "already answered".

**Transport.** `mcp_answer` goes to the bridge as an `McpAnswerQuestionRequest` on `mcp.manage`.
- **Waiting.** Its reply is the resumed tool call's outcome. The agent side waits for the
  tool-call response budget, not the shorter management timeout.
- **Recovery.** The result gets the same pinning and metrics as any MCP tool result, but not
  recovery: recovery retries a call with filled-in arguments, and the original arguments stay in
  the bridge. The hand-back itself is an ordinary, non-JSON result that recovery leaves alone.

**Registration.** `mcp_answer` is offered only while some connected server is in hand-back
mode, which the bridge reports in each server's summary. Every other run's tool list stays as
it is (#613).

## Lifetime and limits

| Setting | Default | |
|---|---|---|
| `handbackTtlMinutes` (per server) | 30 | After this, the parked call is cancelled. Under MRTR the server holds nothing for it, so there is nothing to tell the server. A later `mcp_answer` gets "expired". |
| `McpBridge:MaxPendingQuestionsPerSession` | 5 | Past this, new questions for the session are declined in-band. |
| `McpBridge:MaxPendingQuestions` | 50 | Bridge-wide cap on parked calls. |

- **The parked call ignores the tool-call timeout.** `toolTimeoutMs` bounds each *active*
  stretch (before the question, and after the answer), not the time the question waits. The
  TTL bounds that. The call's timeout is suspended when it parks and restarted in full when
  the answer arrives.
- **Server-side cost varies with how the server asks.**
  - A server that throws `InputRequiredException` holds nothing.
  - A server that calls `ElicitAsync` inside its handler, under MRTR, keeps that handler
    suspended until the retry arrives. Its own limits apply, and a long wait may find the
    server has given up. Hand-back suits the first kind; `design/research-agent-mcp.md` and
    `design/advisor-council-mcp.md` both use `InputRequiredException`.

## Pending ledger and restart recovery

The parked call can't survive a restart, but the fact that it was waiting can, along with what
it was doing. A restart must never leave a question silently dangling. The rules:

- The bridge knows **deterministically** which calls a restart interrupted.
- The session that made each call is told **proactively**, without waiting for it to try
  `mcp_answer`.
- The notice carries enough **context about the original call** for a freshly restarted agent
  (no in-memory state, only its conversation) to decide whether to redo it, and how.

### What is recorded

One entry per handed-back question. It's written **before** the hand-back is returned to the
agent (write-ahead), so any question an agent has seen has a ledger entry. An example entry:

```json
{
  "questionId": "q_7f3c2a…",
  "status": "pending",
  "sessionId": "abc123",
  "createdAt": "2026-10-07T14:02:11Z",
  "expiresAt": "2026-10-07T14:32:11Z",
  "call": {
    "server": "research",
    "tool": "research",
    "toolDescription": "Research a topic using web search and page fetching, then synthesise a concise answer.",
    "arguments": "{\"question\":\"Tell me about Mercury\",\"context\":\"for a telescope night\"}",
    "startedAt": "2026-10-07T14:02:09Z",
    "round": 1,
    "earlierRounds": []
  },
  "triggeredBy": {
    "at": "2026-10-07T14:01:58Z",
    "userExcerpt": "I'm planning a telescope night next week and want to see Mercury — can you look into it?"
  },
  "question": {
    "message": "Which Mercury do you mean?",
    "fields": [
      { "name": "meaning", "type": "one of: planet, element, band", "required": true }
    ]
  },
  "notifiedAt": null,
  "resolvedAt": null
}
```

Why each part is there:

| Part | Tells the restarted agent |
|---|---|
| `call.server`, `call.tool`, `call.toolDescription` | *What* was being done. The description is the tool's own, from `tools/list`, truncated to 300 characters, because the restarted agent may not have that tool's schema in context. |
| `call.arguments` | *How* to redo it: the arguments the agent sent. |
| `triggeredBy.userExcerpt` | *Why* it was done: the last user message in the session when the call started. That's the request the call was serving. |
| `question` | *What the server still needed* when the call stopped, so the redo can include it up front (in a `context` argument, say) and not get stuck on the same question. |
| `call.round`, `call.earlierRounds` | What was already settled in this call: earlier questions, with the action and the **names** of fields answered. Never the values. |
| `createdAt`, `expiresAt`, `call.startedAt` | Whether the request is stale enough that redoing it no longer makes sense. |

**Content rules:**
- **Arguments** go through `LlmElicitationResponder.RedactArguments`: credential-named keys are
  redacted, and secret-shaped text inside other values is scrubbed.
- **`userExcerpt`** goes through `McpSecretScrubber` and is capped at 500 characters.
- **Server-written text** (question, field names, options, tool description) is flattened, as
  everywhere else.
- **Never stored:** answer values, and anything from the server's continuation (the bridge never
  has `requestState`). The ledger records *what was asked and why*, not what anyone said in reply.

### Where, and in what shape

- **Location:** a single JSON file on the agent's volume, by default
  `/data/agent/mcp/pending-questions.json` (`McpBridge:PendingLedgerPath`). It's a persisted
  store, so it has a top-level `version` and follows `design/schema-migrations.md`: a change the
  tolerant deserializer can't absorb bumps the version and ships an `ISchemaMigration`.
- **Writes:** the bridge is the only writer. Writes are serialized, and each one goes to a
  temporary file that is then renamed over the old one, so a crash mid-write leaves the
  previous ledger intact.
- **Size is bounded:** at most `MaxPendingQuestions` entries can be pending at once, and resolved
  entries are purged 24 hours after they resolve.

### Lifecycle

```
pending ──answered / declined / expired──► resolved          (normal path; resolvedAt set)
pending ──process restarts──► interrupted ──notice delivered──► notified ──24 h──► purged
```

### Startup reconciliation

Before the bridge accepts tool invocations:

1. **Mark.** Every `pending` entry becomes `interrupted`. No parked call can have survived, so
   this is certain, not a guess. Entries past `expiresAt` become `expired` instead and aren't
   announced, because their question had already lapsed.
2. **Notify.** For each `interrupted` entry whose session is a user conversation
   (`session/{id}`), use the path A2A results use today (`A2ATaskResultHandler`):
   - put the full entry in the session's working memory at `mcp-interrupted/{questionId}`
     (24 h TTL);
   - inject a synthetic turn, so the next agent turn in that session sees it whether or not the
     user is mid-conversation;
   - publish the same text to the user as a fixed-text reply, with no model run at startup, so
     the user learns of it without having to speak first:

   > [rockbot] A tool call was interrupted by a restart. You had called `research` on the
   > `research` server (arguments: question "Tell me about Mercury", context "for a telescope
   > night") because the user asked: "I'm planning a telescope night next week and want to see
   > Mercury…". It was waiting for an answer to "Which Mercury do you mean?" (meaning: planet |
   > element | band). That call is gone and can't be resumed. If it's still needed, call the tool
   > again, and include the answer in the arguments if the tool takes it (for example in
   > `context`), or ask the user first. Full details: `get_from_working_memory("session/abc123/mcp-interrupted/q_7f3c2a…")`.

   Interrupted calls from subagents are logged and marked, not announced. The run that made
   them doesn't outlive a restart. A question a subagent escalated is bound to its primary
   session, so it is announced there, naming the subagent that made the call.
3. **Mark notified.** Delivery is at least once. A crash between notifying and marking may
   repeat a notice, and the working-memory key and `questionId` let a repeat be recognized as
   one.

A late `mcp_answer` for an interrupted question gets the same context back, so whichever way the
agent finds out, it gets the same deterministic explanation.

## Interaction with responders

`handback` replaces the server's responder for that server. The `conversation` responder stays
the right choice when an immediate, in-band answer matters more than letting the agent or user
decide. Research's disambiguation question, for example, is usually settled by the conversation.
The two can't be combined per question in this design; that's worth revisiting once there's
data on how often each path is used.

## url mode (#872)

A URL-mode elicitation (Foragent's takeover: sign-in, captcha, 2FA in its remote browser) is not a
question for the agent. With `"url": true` in the server's own policy the link goes straight to
the user's chat, the server is answered `accept`, and the server's own bounded hold covers the
wait (see `design/mcp-elicitation.md`). Nothing is parked here. A plain call that fails with
`-32042 UrlElicitationRequired` (#883) sends its links the same way; there is no hold, so the
model is told the tool hasn't run and to call it again once the user is done.

Until MRTR `InputRequiredResult` hand-backs can be resumed across that hold (#661), two cases
can't be resumed in place:

- **A takeover or confirmation the user doesn't finish within the server's hold** (Foragent's
  `HoldTimeout`). The task comes back `status: suspended` with a `sessionRef`; the model calls
  `browser_task` again with that `sessionRef` once the user is ready. The `browser-task` starter
  guide tells it so.
- **A confirmation (form mode) from a run with no user** (patrol, scheduled). The responder
  declines it, the server returns `rejected`, and nothing was done. Delivering such a confirmation
  to the user from the background is #661's job.

## Observability

- **Metrics:** questions handed back, answered, declined by the agent, expired, rejected (with
  a reason label), interrupted by a restart, interruption notices delivered, and parked calls
  (gauge).
- **Logs:** server, tool, session, `question_id` and outcome. Never answer values.

## Security summary

- **Server text** (question, fields, options) is untrusted, flattened, and marked as server
  content in the tool result.
- **Answers** pass the same schema validation as every other elicitation answer. Credentials
  are declined before the agent ever sees the question.
- **Session binding** and **unguessable ids**: a question can only be answered by the
  conversation that caused it.
- **Decisions require a user turn** after the hand-back. The agent can't confirm on the user's
  behalf.
- **The pending ledger holds context, never answers.** Arguments are redacted and scrubbed, the
  user excerpt is scrubbed and capped, server text is flattened, and answer values and server
  continuations are never written.
- **Opt-in per server**, never through the bridge-wide default. A model-registered server can't
  opt in:
  - `mcp_register_server` has no elicitation field, so such a server only ever inherits
    `DefaultElicitation`.
  - An entry with its own elicitation block is the operator's (#603), and the model can't
    replace, re-point or remove it.
- **Only callers that can answer** (`rb-mcp-handback`) get a hand-back. Wisps, and runs without
  `mcp_answer`, get the server's responder.

## Phases

1. **Bridge:**
   - `PendingQuestionStore`, backed by the durable pending ledger (write-ahead, atomic writes,
     status transitions, purge);
   - hand-back mode in `McpElicitationCoordinator`, with a signal to the invoke path;
   - the invoke path's first-of (result | hand-back);
   - TTL and caps.

   Tested with the MRTR harness from #607 (hand-back, answer, second question, decline, expiry,
   wrong session), plus ledger tests (write-ahead, crash-safe write, purge, schema version).
2. **`mcp_answer`:** a management tool in `McpManagementExecutor`, registered only while a
   hand-back server is connected; a bridge management handler; validation, and the user-turn
   check through `IConversationMemory` (the bridge runs in the agent process); the run marker
   and the `rb-mcp-handback` header.
3. **Restart recovery:** startup reconciliation (pending → interrupted or expired), the
   working-memory entry and synthetic turn for each user session, notified-marking, and the
   "interrupted" answer to a late `mcp_answer`. Tested by writing a ledger with pending entries,
   starting the bridge, and checking the notices.
4. **Agent guidance:** the `mcp_answer` description, a directives section and the `mcp` tool guide
   (the per-mode orientation stays fixed, for the prompt cache): answer from context when you can,
   ask the user when you can't, never guess a decision, and on an interruption notice decide
   whether the original request still needs doing before redoing the call.
5. **UI (#660, done):** render the structured question as a form in the Blazor UI, so the user
   answers the server's form directly. That's the strongest guarantee for decision fields. See
   [The question as a form](#the-question-as-a-form).

## Open questions

1. **Resume after a restart.** With the pending ledger, a restart is detected and announced, but
   the interrupted call must be redone. Ask the SDK maintainers for a way to receive
   `InputRequiredResult` instead of auto-resolution. The ledger could then store `requestState`
   (encrypted at rest; it's the server's opaque continuation), and reconciliation could re-park
   the call instead of announcing an interruption.

   **Status (2026-11-01, #661): blocked upstream.** Asked in
   [modelcontextprotocol/csharp-sdk#1985](https://github.com/modelcontextprotocol/csharp-sdk/issues/1985).
   - **2.3.0 (2026-10-20) and upstream `main` change nothing here.** `McpClientImpl.SendRequestAsync`
     still resolves every `input_required` result through the client handlers, retrying up to
     10 rounds, and doesn't return the `InputRequiredResult` on any path.
   - **Re-issue already works.** `RequestParams.InputResponses` and `RequestParams.RequestState`
     are public setters, so a resume could go through `CallToolAsync(CallToolRequestParams)` with
     the original arguments, the answers and the saved state. Only capturing `requestState` is
     missing.
   - **Workaround considered, not built:** wrap the client `ITransport`. In `SendMessageAsync`,
     map each outgoing `tools/call` id to the current `HandbackCall`; it runs on the caller's
     flow, so the elicitation call scope is visible. Then read `requestState` from the matching
     `input_required` response before the session handler does. Against it:
     - `McpClientImpl` checks the concrete transport type (`is SseClientSessionTransport` for the
       initialize fallback, `is StreamableHttpClientSessionTransport` for a log), so a wrapper
       changes behaviour and would have to skip SSE.
     - A resume needs the *unredacted* original arguments, but the ledger keeps them redacted on
       purpose. They'd need encryption at rest too, and the agent process has no facility for that
       yet.
     - Ledger entries are per question, but a round with several input requests needs every
       answer before it can resume.
     - The server may sign `requestState` with a TTL, so a resume can still fail. It would fall
       back to today's interruption notice.
     - Only MRTR sessions benefit. Legacy `elicitation/create` servers have no state to keep.

   If an API lands, the resume path needs ledger schema v2 with a migration
   ([schema-migrations.md](schema-migrations.md)) and encrypted storage for `requestState` and the
   arguments.
2. **Asynchronous tools.** Resolved by #658. A background task's input request uses the same
   hand-back: the pending store (an entry now carries the `taskId`), `mcp_answer` and the chat
   form. Since `tasks/get` returns the input request as data, nothing is parked; the question is
   delivered to the session as its own turn, `mcp_answer` replies at once that the answer was
   sent, and the task's poll sends it with `tasks/update`. Because the task (and its question)
   lives on the server, a restart doesn't announce an interrupted call: the next poll asks again.
   See `design/mcp-bridge.md`, "Long-running tools".
3. **Per-question routing.** Could a server's choice-only questions go to `conversation` in-band
   and everything else hand back? That would be simple to add to the coordinator once both
   paths have usage data.

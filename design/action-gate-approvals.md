# Consequential-action approvals and autonomy rules (#871)

The consequential-action gate (#685) used to **refuse** an external change the user's message
didn't ask for. It now **asks**. The planned call is stored with its exact arguments and shown to
the user as an Approve/Reject card. Per-tool autonomy rules decide when to ask, and they apply to
scheduled, patrol and A2A runs too.

## What is gated

This is unchanged from #685 (`ConsequentialActions.IsConsequential`). A call is gated when it
writes and it does one of these:

- reaches an MCP server (`mcp_invoke_tool` or a typed `{server}__{tool}` wrapper);
- creates or cancels the agent's own scheduled automation;
- is listed in `AgentHost:ConsequentialActionGate:ExternalTools`.

Agent-local writes (files on the volume, memory, skills, rules) are never gated.

## Autonomy levels

| Level | Behaviour |
|---|---|
| `auto` | Run without asking. |
| `if-asked` | Run when the originating user message asked for it (the regex, then the decision model). Otherwise queue it for approval. On a run no user message started, the call is queued. |
| `ask` | Always queue for approval, even when the user asked and even from scheduled, patrol or A2A runs. |
| `never` | Refuse. |

When no rule matches, user turns and their subagents get `if-asked`. Scheduled, A2A, background and
unknown runs get `auto`. These defaults are #685's behaviour.

## Rules store

The rules are agent state, not configuration, kept like the watch rules in
`{AgentProfile:BasePath}/action-gate/rules.json` and written by `set_action_rule` and
`remove_action_rule`. Its format:

```json
{
  "version": 1,
  "rules": [
    { "id": "rule-1", "server": "calendar*", "origins": ["scheduled"], "level": "ask", "note": "patrol asks before calendar writes" },
    { "id": "rule-2", "tool": "send_*", "level": "ask" },
    { "id": "rule-3", "server": "todo", "level": "auto" }
  ]
}
```

- `tool` is a glob matched against the effective tool name (the generic proxy's target).
- `server` is a glob matched against the MCP server.
- `origins` lists `RunOrigin` log names: `user-turn`, `subagent-of-user-turn`, `scheduled`, `a2a`, `background`, `unknown`.
- An unset criterion matches anything. The most specific matching rule wins (tool > server >
  origins); between equally specific rules, the stricter level wins.
- The store re-reads the file, asynchronously, whenever its timestamp or size changes. This is checked when
  a consequential call is gated, so the gate never acts on a stale copy.
- If the file fails to parse, the previous rules stay in force, and rule changes are refused until
  the file is fixed, so a change never overwrites it.

Only the user sets rules. `set_action_rule` and `remove_action_rule` require
`ActionGateScope.IsDirectUserTurn`, the same requirement as #853's watch instructions. A change
that loosens policy also requires that the turn didn't read as information-only. Loosening means
any of these:

- adding an `auto` or `if-asked` rule;
- moving a rule to a looser level;
- changing a rule's criteria at all (re-pointing an `ask` rule drops its protection; widening an
  `auto` rule lets more through);
- removing any rule stricter than `auto`.

`list_action_rules` is open to any run. It also lists the dream's open rule suggestions (#880,
below); `dismiss_rule_suggestion` needs a direct user turn like the other changes.

## Pending actions

A gated call that isn't `auto` or `never` becomes a `PendingAction` in
`{BasePath}/action-gate/pending.json`, a versioned `JsonLedger`.

**What it stores.** The tool name, the exact JSON arguments, a deterministic summary built from those
arguments (never written by the model), the run's origin, the conversation (null for
scheduled, patrol and A2A runs), and the created and expiry times (`PendingTtlHours`, default 24).

**Checked before it is queued.** A call that leaves out a required argument is not queued: the model
gets the tool's own "required parameter(s) […] are missing" error with the schema, fixes the call,
and the corrected call comes through the gate again. The schema is the one the call is really made
against: a typed wrapper's, the downstream tool's for `mcp_invoke_tool` (its inner `arguments`), or a
registry tool's registration. With no schema known, the call is queued unchecked. (Seen live: an
approved todo add without its required `due_date` failed only after approval.)

**What the model sees.** The tool result says the call is awaiting the user's approval, not that it
was refused. It tells the model not to retry. An identical pending call in the same session returns
the same id. Identical means the same downstream tool on the same server with equal arguments,
whether it came through `mcp_invoke_tool` or the typed `{server}__{tool}` wrapper (#879: a model
queued one change both ways in one turn and got two cards).

**What the user sees.** A `PendingActionNotice` is broadcast on `user.response.{agent}` to every
frontend:
- Blazor shows a card in the thread and a list in the activity panel.
- The CLI prints a line; `rockbot approvals list|approve|reject` acts on it.
- AG-UI emits `rockbot.pending_action` on the notify stream and serves `GET/POST /approvals`.

**Deciding.** A `PendingActionDecision` on `user.action.decision.{agent}` claims the action
atomically, so a second decision gets `unavailable`.

- **Who may decide.** An action from a conversation can only be decided from that conversation's
  session. Background runs' actions belong to no conversation and can be decided from anywhere.
  - Blazor shows only its own conversation's cards and background ones.
  - AG-UI lists only actions its allowed threads may decide.
  - The CLI is a trusted bus client, so it decides in the action's own session.
- **Unavailable notices.** `unavailable` carries `AnswersSession`, and only that session's
  frontends act on it. Even there it closes a card only while the card is still pending; a card
  already approved keeps waiting for its outcome.
- **When the decision is applied.** It waits for the agent's work slot before it is recorded or
  run. The card appears while the turn that queued the call is still replying, and the
  conversation must read in order.

On Approve:
1. The stored call runs verbatim through its executor: the registry for `mcp_invoke_tool` and the
   scheduling tools, the wrapper catalog for typed wrappers. No model call comes between.
2. The result is relayed into the conversation as a turn. That is the action's own conversation,
   or, for a background action, the session it was approved from.
3. That turn runs as information-only with no user words for the decision model. A further change
   it attempts is queued again, not run.

On Reject, a note is relayed instead.

### Editing before approving (#879)

A card that is almost right ("lunch at 12:30, not 12:00") can be edited and approved. Only the
arguments can change, never the tool or the system it changes.

- **What is editable.** For `mcp_invoke_tool`, the downstream tool's own `arguments`. The proxy's
  `server_name` and `tool_name` are never sent for editing, and an edit is put back into the stored
  envelope, so a frontend can't name another server or tool. For any other tool, the call's whole
  arguments; its name is fixed by the action.
  - A pending notice carries these as `EditableArguments`. A call larger than 4,000 characters, or
    one whose arguments aren't a JSON object, gets none and can't be edited.
- **The form.** When the input schema is flat (text, numbers, yes/no, string choices), the notice
  also carries `EditFields`: the elicitation form model (`McpQuestionField`), with each field
  starting at the current value. Otherwise the frontend edits the JSON. The schema is the same one
  the pre-queue check uses (`PendingActionExecutors`), looked up when the notice is built.
- **Deciding.** `PendingActionDecision.ArgumentsJson` carries the edit. Before anything is claimed,
  the agent rebuilds the full call and checks three things:
  1. the effective tool and target are unchanged;
  2. the arguments fit the schema: required keys present, top-level types right, strings within
     their `enum`, and no undeclared keys where the schema says `"additionalProperties": false`
     (`McpCallDiagnostics.DescribeInvalidArguments`). Only what the edit changed or added is
     judged: a key or value the queued call already had isn't the user's to fix;
  3. with no schema known, the edit only has to be a JSON object.
- **Refused edits.** The action stays pending. The deciding session gets a pending notice with
  `EditError` and `AnswersSession`, and its card stays open with the error.
- **Accepted edits.** The claim replaces `ArgumentsJson` in the same atomic step. The queued
  arguments move to `OriginalArgumentsJson`, and `EditedBy`, `EditSummary` and a rebuilt `Summary`
  are recorded. The edited call then runs verbatim, as above.
- **No-op edits.** An edit equal to the queued arguments (formatting aside) is a plain approval.
- **What the model sees.** The decision turn ("I edited and approved…") and the result turn ("after
  editing its arguments (start: 12:00 → 12:30), RockBot ran the edited call exactly as approved")
  both name the changes, so the reply describes what actually ran.
- **Frontends.**
  - Blazor: an **Edit…** button opens the form, or a JSON editor that checks the JSON before
    sending.
  - CLI: `rockbot approvals approve <id> --args '<json>'`, or `--edit` to open `$VISUAL`/`$EDITOR`.
    Either one waits for the agent's answer and reports a refused edit. Leaving the editor with
    nothing changed cancels: nothing is approved.
  - AG-UI: `POST /approvals/{id}/approve` with `{ "arguments": {...} }`.
- **Routing.** `AnswersSession` now means "only this session acts on the notice" for any notice,
  not only `unavailable`.

**Background runs.** A scheduled or patrol run never waits. The gate only queues the call, so the
run finishes its turn and the approved call runs later as its own turn.

**Expiry and restarts.** A sweep marks undecided actions `expired` and announces them. An action
left `approved` by a restart is reported `failed` ("may or may not have completed"), never run
twice.

**Not queued.** Native AIFunction tools listed in `ExternalTools` have no executor to replay
them, so the gate keeps #685's refusal for them.

## Audit and metrics

**Audit.** `{BasePath}/action-gate/audit.jsonl` gets one line per event: pending, reused, approved,
executed, failed, rejected, expired, unavailable or edit-refused. Each line records who decided and
when. Arguments are not written. Instead, each line carries `argumentsFingerprint`, the first 16 hex
characters of the SHA-256 of the arguments that run. An edited action also carries
`originalArgumentsFingerprint` and `editedBy`. Since #880, each line also carries `summary`: the
call's shape, with the argument names and no values.

**Metrics** are tagged `rockbot.tool.name` and `rockbot.action_gate.origin`:
- `rockbot.action_gate.pending`, `.approved`, `.rejected`, `.expired`, `.never`;
- `rockbot.action_gate.edited` (approved with edits, also counted as approved) and `.edit_refused`;
- `rockbot.agent.consequential_action.gated`, which still counts every call held back.

**Retention.** The dream's log-retention pass prunes the audit (#880): lines older than
`Dream:LogRetentionMaxFileAge` (30 days) are dropped, then the file is capped at
`Dream:LogRetentionMaxLinesPerFile`. Lines that can't be dated are kept. Pruning holds the
writer's lock, so an append during a prune isn't lost.

## Rule suggestions from repeated decisions (#880)

A dream pass reads the audit and proposes rules. It **never sets one**. See
[dream-service.md](../docs/dream-service.md#action-rule-suggestions) for the counting.

- **What it proposes.** One rule per (tool, target, origin), with the evidence:
  - the same change approved `ActionRuleSuggestionMinApprovals` (5) times with none rejected →
    one step looser (`ask` → `if-asked` for chat turns, `ask` → `auto` otherwise, `if-asked` → `auto`);
  - rejected `MinRejections` (3) times with none approved → `never`;
  - from a scheduled, A2A or background run, expired `MinExpirations` (3) times with none approved →
    `never` for that origin, naming the scheduled task and offering to turn it off instead.
- **What doesn't count.** An approval the user edited first (or tried to) blocks loosening: it says
  "not as queued". Decisions made before the rule now in force was set don't count, so adopting
  `ask` → `if-asked` doesn't lead straight to an `auto` suggestion from the same approvals.
- **How it reaches the user.** One message on the `scheduled` session (channel
  `action-rule-suggestions`), saying nothing was changed and giving the exact rule. It goes to
  `scheduled`, not `scheduled-system`, because the default chat view hides `scheduled-system` as
  background detail.
  `list_action_rules` also lists open suggestions as "Suggested, not set", with their ids and
  `set_action_rule` arguments.
- **Adopting.** The user says yes in their own message, in any conversation. The agent finds the
  suggestion in `list_action_rules` and calls `set_action_rule`. The usual guards apply: a direct
  user turn, and for loosening, a message that reads as a request.
- **Declining.** `dismiss_rule_suggestion(id, reason?)`, also only in a direct user turn, marks it
  declined and touches no rule. A declined suggestion stays quiet for the suggestion window. After
  that it needs as many new decisions after the "no" as the threshold. An offered suggestion the user
  ignores isn't repeated for `ActionRuleSuggestionRepeatAfter` (7 days), and then only on new decisions.
- **State.** `{BasePath}/action-gate/rule-suggestions.json` (`version: 1`) keeps each suggestion's
  status: `open`, `declined`, `adopted` (the rules now cover it) or `lapsed` (the pattern went away).
  If the file can't be read in full, nothing is offered or dismissed until it is fixed, so a
  recorded "no" is never overwritten.
- **What the audit gives it.** Each line carries `summary`, the call's shape with argument names and
  no values (`create_event on calendar (title, start)`), so the evidence can quote recent calls without
  the audit recording what the arguments were. Lines written before #880 have no summary; the
  evidence then shows dates only.

## Push notifications (#881)

A pending action from a run no user started reached nobody unless a frontend happened to be open,
so it expired unseen. `ApprovalPushService` (in the agent, beside `PendingActionService`) handles
this:

- **What it pushes.** Newly added pending actions (not `reused` ones) whose origin is in
  `Push:Origins` (default: `scheduled`, `a2a`, `background`, `unknown`). `EnqueueAsync` offers
  each one after publishing its notice.
- **Batching.** The first action opens a window of `BatchWindowSeconds` (60). When the window
  closes, each action is re-read from the store and kept only while it is still `pending` and
  unexpired. One ntfy message lists them all, up to five, then "…and N more".
- **What the message carries.** `PendingAction.Summary`, or the values-free
  `PendingActionSummary.BuildShape` with `Detail=shape`, plus the source and the earliest expiry in
  the user's zone (`AgentClock.Zone`). It also links to `{LinkUrl}/?approvals=1`, which opens the
  Blazor activity panel's approvals list. It never carries the arguments or a credential.
- **Deciding.** There is no Approve button in the notification. Deciding stays with the frontends
  that authenticate the user.
- **Quiet hours** hold a due batch until they end, and it is then re-checked.
- **Reminders.** `ReminderBeforeExpiryMinutes` sends at most one reminder per action, from a
  once-a-minute scan of the store.
- **Transport.** Since #896 the batch is published as an approval `UserNotification` and delivered by
  the ntfy sink, with ntfy JSON publishing (`POST {Server}/` with a `topic` field). See
  [docs/notifications.md](../docs/notifications.md). The token is a bearer token from the Secret or
  user-secrets: `AgentHost__ConsequentialActionGate__Push__Token`, or
  `AgentHost__Notifications__Ntfy__Token`.
- **State.** All of it is in memory; see [docs/approval-push.md](../docs/approval-push.md#limits).

## Not done here

- Agentic-browser submit confirmations.

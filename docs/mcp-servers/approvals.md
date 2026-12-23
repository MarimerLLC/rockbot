---
title: Approvals
parent: MCP servers
nav_order: 4
---

# Approvals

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

To try it without a server of your own, add the test mailbox ([`tools/RockBot.TestMcp`](https://github.com/MarimerLLC/rockbot/tree/main/tools/RockBot.TestMcp)):

```bash
docker compose -f compose.yaml -f compose.testmcp.yaml up -d --build
```

---
title: Watches
parent: MCP servers
nav_order: 7
---

# Watches: told when something changes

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

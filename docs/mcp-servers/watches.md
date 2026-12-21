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

## Conditions: told only when it matters

A watch can carry a `condition`, a yes/no question about the new content, such as "Has everyone
required responded, or has someone required ruled out every time?". At each change the bridge asks
the [decision model](../models.md#decision-model) first, and wakes the session only when the
answer isn't a sure no:

- **A no at or above `minConfidence`** (0.9 by default, 0.5 to 1) is skipped: the new content
  becomes the baseline and nobody is woken.
- **A yes, a less sure no, or no answer at all** (no decision model, an error, too much content)
  wakes the session as before. The event says what the condition was judged, and how many changes
  were skipped since the last one it heard of.
- **`maxSkips`** (6 by default; 0: no limit) changes in a row may be skipped; the next one wakes
  the session anyway, so a wrong "no" costs a delay, never the news.

The agent's `watch` tool takes `condition`, `min_confidence` and `max_skips`; an `AutoWatch` rule
takes `Condition`, `MinConfidence` and `MaxSkips`, which is where most of the savings are:

```json
"AutoWatch": [ {
  "Tools": [ "create_event", "propose_more_slots" ],
  "Uri": "scheduler://events/{shortCode}/status",
  "Instructions": "When everyone has responded, tell me the tally and recommend a time.",
  "Condition": "Has everyone required responded, or has someone required ruled out every time?"
} ]
```

Each decision is a line in `decisions.jsonl` in the bridge's data directory (watch, condition,
answer, confidence, whether it was skipped), to set thresholds by. `rockbot ops` and the web
client show a watch's condition and how many changes it has skipped.

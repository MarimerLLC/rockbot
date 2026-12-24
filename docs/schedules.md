---
title: Schedules
nav_order: 7
---

# Schedules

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

A schedule's replies go to the notification feed. The next message you write in a chat also tells
that chat what reached the feed from elsewhere since you last wrote there, so you can ask about a
briefing in any chat. It carries the newest five, long ones shortened; a new chat looks back an hour.

A schedule can have a gate: a command run in the workspace before each fire. Exit 10 means
nothing new, and the model isn't called (up to `max_skips` fires in a row); exit 0 runs the fire
with the gate's output. A gate can ask the [decision model](models.md#decision-model) a question
a script can't settle:

```bash
rb mcp call mail list_unread '{}' | rb decide "Is any of this mail from a person and needs a reply?" yes no
```

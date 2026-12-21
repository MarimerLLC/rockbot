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

---
title: Usage
nav_order: 8
---

# Usage

Every model call's tokens and estimated cost are recorded by the Host as it happens, so usage
never depends on asking the model:

```bash
rockbot usage                      # last 24 hours, 7 and 30 days; by model; the newest runs
rockbot usage --days 30 --runs 50 --session cli
```

`GET /usage` on the Host returns the same as JSON.

The web UI's usage view (Agent info) shows those calls and what they cost, including when a
[fallback](models.md) answered for another model.

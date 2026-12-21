---
title: Operations
parent: MCP servers
nav_order: 5
---

# Operations: slow tools in the background

A server whose tools can run as tasks (the MCP Tasks extension) gets `"Tasks": true`. Then a
call to a slow tool starts on the server and returns at once with an operation id (`op-…`); the
bridge checks on it and sends the result to the session that called, as an event, when it ends.
Tools the server runs at once answer as usual. An operation that hasn't ended after
`TaskTimeoutMinutes` (default 60) is cancelled on the server and reported timed out; one that
survives a restart of the bridge is checked again; one its server forgets is reported lost.

```bash
rockbot ops               # what is running; --all for recent ones that ended
rockbot cancel op-1a2b3c4d
```

Scripts see and stop their own session's operations with `rb ops list` and `rb ops cancel ID`;
`rb mcp call` exits 5 when a call went to the background. ("Own session" is the session the
script names, as for every `rb` call: it keeps scripts to their own work, but the sandbox has one
token, so it is not a wall between sessions.) When a background run ends, the
operations it started pass to the session that started the run. An ending (or any other event
from the bridge) for a session the Host no longer has goes to the `operations` session, whose
replies reach your notification feed, so nothing is dropped. The test MCP server's
`research` tool runs as a task, so `compose.testmcp.yaml` shows it.

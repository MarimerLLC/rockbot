---
title: Questions
parent: MCP servers
nav_order: 6
---

# Questions: only you answer them

A server may ask you something during a call (MCP elicitation), if its settings say
`"Elicitation": "ask-user"`; without that the bridge doesn't tell the server it can ask. The
question goes to your phone (when push is set up — see [Notifications and location](../notifications-location.md)) and to the session, as a question operation;
the agent is told what is asked but can't answer it. A task's question survives a restart of the
bridge; a plain call that asks one waits in the background and is reported lost if the bridge
restarts first. The call's timeout doesn't count the time the question waits; a question nobody
answers in `QuestionHours` (default 24) lapses, and the server hears "cancel".

```bash
rockbot answer op-1a2b3c4d                 # shows the question and asks for each field
rockbot answer op-1a2b3c4d --set region=emea
rockbot answer op-1a2b3c4d --decline       # or: rockbot cancel op-1a2b3c4d
```

Answers are checked against what the server asked for, with nothing converted; a question that
asks for something like a password or a key is declined without reaching you; a link a server
asks you to open goes to you only, never to the agent. The agent asks its own questions with
`ask_user` from runs nobody is watching (a schedule, a background run); you answer those the same
way, with `--text`, and your reply comes back to the session that asked. The test server's
`market_report` tool asks which region the report should cover.

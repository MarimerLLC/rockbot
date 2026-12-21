---
title: A2A agents
nav_order: 5
---

# A2A agents

The agent talks to other AI agents over [A2A](https://a2a-protocol.org) with its `a2a_send` tool
(scripts: `rb a2a list` and `rb a2a send AGENT MESSAGE`), again only through the bridge, which
holds their keys. List them in `config/bridge.json` beside the servers:

```json
"Agents": {
  "social": { "Url": "https://social.example.com/a2a", "Headers": { "X-Api-Key": "the agent's key" }, "Effect": "writes" }
}
```

`Url` is the agent's JSON-RPC endpoint: messages and keys go only there, and the agent card is read
from that URL's origin (`/.well-known/agent-card.json`). `Effect` says whether a message needs your
approval, as for MCP tools: `writes` (the default) and `destructive` ask, `read-only` doesn't. An
agent can act on what it is told and the bridge can't see inside a message, so the default asks.
Autonomy rules name the agent as `Server` and `send` as `Tool`. An agent that answers at once
answers the call; one that takes a while runs as an operation, like an MCP task: the bridge
follows it (`GetTask`, after a restart too), stops it at `TaskTimeoutMinutes` (default 60), and
its answer reaches the session as an event. `TimeoutSeconds` (default 60) bounds each request.

You can add agents from the web UI too: they are kept in `servers.json` under the bridge's data
directory, beside the MCP servers' (see [MCP servers](mcp-servers.md)), and a name bridge.json
defines wins and stays read-only. Their keys stay in the bridge: once saved, the UI shows them
as `••••••`, and sending that mask back keeps the stored value.

An agent can ask for input on its task. The session gets the agent's question as an event, and the
model answers it with `a2a_send` and the operation id (`rb a2a send AGENT ANSWER --operation ID`):
the answer continues the agent's own task, never a new one. The deadline is paused while the agent
waits. The model answers what it knows and asks you, with `ask_user`, for what only you know. An
agent that asks for authorization fails the operation: rockbot can't sign in for it.

To try it, add the test agent ([`tools/RockBot.TestA2A`](https://github.com/MarimerLLC/rockbot/tree/main/tools/RockBot.TestA2A)) as `helper`: it answers at once,
researches slowly ("research …"), fails ("fail …"), and asks for input ("report …").

```bash
docker compose -f compose.yaml -f compose.testa2a.yaml up -d --build
```

## Other agents asking rockbot

Other agents can ask rockbot for something over A2A too. The bridge serves them on a listener
of its own, which offers only the agent card (`/.well-known/agent-card.json`) and the A2A endpoint
(`/a2a`); `compose.inbound.yaml` publishes it on `ROCKBOT_A2A_PORT` (default 5296, this
machine only). Each caller has a name and a key, which it presents as `X-Api-Key` or a bearer
token; unknown callers are refused:

```json
"Inbound": {
  "Callers": { "social": { "Key": "the key you gave it" } },
  "PublicUrl": "https://rockbot.example.com/a2a"
}
```

A caller's conversation (its `contextId`) is a session of its own, of kind `a2a`; its message is
labelled as that agent's words, not yours, so it is never your instruction or approval, and
anything consequential it leads to waits for your approval as usual. What only reads doesn't wait:
a caller can have the agent look in its memory, workspace or read-only tools and answer from them,
so add only callers you trust with what the agent can read. The run's reply is the
answer to the caller's task. The model can ask the caller for something first (`a2a_reply`); the
caller's answer continues the same session. A task waits up to `ReplyTimeoutMinutes` (default 30)
for its answer, and the open ones are lost if the bridge restarts. A reply that comes after the
caller stopped waiting goes to your feed instead.

```bash
docker compose -f compose.yaml -f compose.inbound.yaml up -d
```

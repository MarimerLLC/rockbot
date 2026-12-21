---
title: MCP servers
nav_order: 4
has_children: true
---

# MCP servers

The agent reaches MCP servers only through the bridge, with the `mcp_search` and `mcp_call`
tools; it never sees a server's URL or key. List your servers in `config/bridge.json` (copy
[`config/bridge.example.json`](https://github.com/MarimerLLC/rockbot/blob/main/config/bridge.example.json);
the file is ignored by Git and mounted into the bridge only):

```json
{
  "Bridge": {
    "Servers": {
      "mail": {
        "Url": "https://mail-mcp.example.com/mcp",
        "Headers": { "X-Api-Key": "the server's key" },
        "DeniedTools": [ "delete_message" ]
      }
    }
  }
}
```

Each server takes `Url`, `TransportMode` (`auto`, `sse` or `streamable-http`), `Headers`,
`AllowedTools`, `DeniedTools` and `TimeoutSeconds` (default 60). The bridge picks up changes to
the file without a restart, retries servers that are down every minute, and notices when a
server's tools change.

You can add servers from the web UI too: they are kept in `servers.json` under the bridge's data
directory and merged into the same options, and the bridge picks them up without a restart. A
name bridge.json or the environment defines wins: it stays read-only, and the UI marks it so. A
key never leaves the bridge: once saved, the UI shows it — and any OAuth client secret — as
`••••••`, and sending that mask back keeps the stored value. A key in the URL path is not masked,
so put keys in headers, not in the URL path.

Scripts the agent writes reach the same servers from the sandbox with `rb`:

```bash
rb mcp search "unread mail"
rb mcp call mail read_inbox '{"limit": 5}'    # files it returns are saved under inbox/
```

`rb` holds no server key either: the sandbox has a token of its own
(`ROCKBOT_BRIDGE_SANDBOX_TOKEN`), which the bridge accepts for MCP search and call only.
Calls are attributed to the session and run whose `shell` command started the script. A `.env`
made before `rb` existed lacks that token; add it with any random value (`openssl rand -hex 32`).

## What the children cover

- [Web](mcp-servers/web.md) — search and read pages, through the web MCP server
- [Files](mcp-servers/files.md) — servers that take and give files
- [OAuth sign-in](mcp-servers/oauth.md) — servers that need you to sign in
- [Approvals](mcp-servers/approvals.md) — a call that changes something waits for you
- [Operations](mcp-servers/operations.md) — slow tools in the background
- [Questions](mcp-servers/questions.md) — a server may ask you something during a call
- [Watches](mcp-servers/watches.md) — told when an MCP resource changes

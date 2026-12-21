---
title: OAuth sign-in
parent: MCP servers
nav_order: 3
---

# Servers that need you to sign in (OAuth)

For a server that uses OAuth, set `"Auth": "oauth"` and no `Authorization` header. The bridge
registers itself with the server's authorization server unless you give `OAuth.ClientId` (and
`OAuth.ClientSecret` for a confidential client); `OAuth.Scopes` are asked for when the server
doesn't say which it wants.

```json
"calendar": { "Url": "https://calendar-mcp.example.com/mcp", "Auth": "oauth", "AllowedTools": [ "list_events" ] }
```

Then sign in, in a browser on the computer that runs the stack:

```bash
rockbot signin calendar     # opens the sign-in page, waits until the bridge is connected
rockbot signin              # lists the servers that use OAuth and where each stands
rockbot signout calendar    # deletes the bridge's tokens for it
```

The browser comes back to the Host (`http://127.0.0.1:5295/mcp-oauth/callback` by default, the
one Host address that takes no token), which hands the code to the bridge. The bridge keeps the
tokens in its data volume, owner-only, and refreshes them; the Host and the model never see them.
Until you sign in, the agent is told to ask you to. If the Host is reached at another address,
set `ROCKBOT_OAUTH_REDIRECT_URI` in `.env`.

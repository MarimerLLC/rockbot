---
title: "Web: search and read pages"
parent: MCP servers
nav_order: 1
---

# The web: search and read pages

The agent has no route to the internet of its own.
[`servers/RockBot.Web`](https://github.com/MarimerLLC/rockbot/tree/main/servers/RockBot.Web) is an MCP server
for that: `web_search` (Brave Search) and `web_fetch`, which returns a whole page as Markdown
(text files as they are, PDFs and images as files), reads GitHub issues and pull requests
through the API, and retries pages that need JavaScript or hide behind a cookie banner in a
headless Chromium. It browses anonymously, reaches only public addresses, and says so when a
page asks for a sign-in. A long page is cut and saved under `.out/` like any long result, so
the agent can grep it.

```bash
# BRAVE_API_KEY in .env for web_search; web_fetch needs no key
docker compose -f compose.yaml -f compose.web.yaml up -d --build
```

The web server is added to the bridge as its `web` server. See [Servers that take and give files](files.md) for how the bridge moves the files `render_html` screenshots back and forth.

---
title: Getting started
nav_order: 2
---

# Getting started

Run RockBot with Docker Compose. It runs as four containers:

| Container | Holds | Network |
|---|---|---|
| `host` | The agent: kernel, model loop, AG-UI channel. **No credentials**, no Docker access | Reaches the bridge and the sandbox; its port is published on 127.0.0.1 for your clients |
| `sandbox` | The model's shell and the workspace (`/work`). No credentials | Internal only: no route to the internet |
| `bridge` | **Every key**: model provider keys, MCP server keys and OAuth tokens | The only container with a route out |
| `ui` | The web UI. Holds the Host's access token | Reaches the Host; its port (5290) is published on 127.0.0.1 |

The Host reaches the model provider through the bridge, which adds the key, so a bug in the agent
cannot leak one. Only random tokens, scoped to each pair of containers, cross between them.

```bash
scripts/init-env.sh              # writes .env with fresh tokens (Git Bash on Windows)
# edit .env: set ANTHROPIC_API_KEY, or LOCAL_MODEL_ENDPOINT for an OpenAI-compatible server
docker compose up -d --build
```

Or copy [.env.example](https://github.com/MarimerLLC/rockbot/blob/main/.env.example) to `.env`
yourself and fill in the values it lists: the five inter-container tokens, your keys (the model
provider keys, and a Brave Search API key for `web_search`), and the settings (the default model
alias, your home time zone, the Host's port). Never commit `.env`.

## Chat with the CLI

Then chat with the CLI ([`src/RockBot.Cli`](https://github.com/MarimerLLC/rockbot/tree/main/src/RockBot.Cli)),
using `ROCKBOT_ACCESS_TOKEN` from `.env`:

```bash
export ROCKBOT_TOKEN="<ROCKBOT_ACCESS_TOKEN from .env>"
dotnet run --project src/RockBot.Cli -- --thread demo                    # REPL
dotnet run --project src/RockBot.Cli -- --thread demo -p "Hello"         # one message
dotnet run --project src/RockBot.Cli -- --thread demo -p "Summarize" --attach report.pdf
dotnet run --project src/RockBot.Cli -- listen                           # notifications
dotnet run --project src/RockBot.Cli -- stop demo                        # stop demo's run
```

## Or use the web client

Or open the Host in a browser (`http://127.0.0.1:5295/` with Compose) and give it the same
token. The web client chats (with the tool calls shown), lists threads (schedule sessions
read-only), follows the notification feed, and handles approvals, operations and questions,
MCP sign-ins and usage. Its Files tab browses the workspace and downloads files, such as Word
documents and PDFs the agent made: the sandbox has pandoc and Python libraries for Word, Excel,
PowerPoint and PDF baked in, since it has no internet to install them. The client is three
files embedded in the Host ([`src/RockBot.Host/ui/`](https://github.com/MarimerLLC/rockbot/tree/main/src/RockBot.Host/ui)), plain
JavaScript with no build step; the token stays in the browser's local storage.

Both clients can also hand files to the agent: the web client's 📎 button and the CLI's
`--attach` upload files with `POST /workspace/uploads` (multipart, 50 MiB per file) and list
their workspace paths in the message's `attachments` forwardedProp, where the agent reads
them with its normal tools.

The new web UI ([`ui/RockBot.Ui`](https://github.com/MarimerLLC/rockbot/tree/main/ui/RockBot.Ui), Blazor Server, with v1's look) runs as the `ui` service at
`http://127.0.0.1:5290/`. It holds the Host's token itself, so the browser never sees it, and
asks for no sign-in unless you turn on `Auth__*`. It is being ported in stages; see the
[web UI plan](web-ui-plan.md).

## Data and settings

`--output jsonl` prints the raw AG-UI events, one per line. The workspace and the agent's data
are Docker volumes (`rockbot_workspace`, `rockbot_host-data`); set
`ROCKBOT_WORKSPACE` in `.env` to a directory to keep the workspace where you can read and
edit it. On Linux that directory must be writable by the containers' user (uid 1654), for
example with `chown 1654 <dir>`.

## Where next

- [Models](models.md) — aliases, retries and fallbacks, background runs
- [MCP servers](mcp-servers.md) — give the agent your mail, calendar and files
- [Clients](clients.md) — the web UI and the CLI in detail
- [Deployment](deployment.md) — from an IDE to Kubernetes

---
title: Clients
nav_order: 9
---

# Clients

Two ways to talk to the agent: the web clients and the CLI. The plain web client and the CLI
present the Host's access token (`ROCKBOT_ACCESS_TOKEN` from `.env`); the Blazor UI holds the
token itself, so your browser never sees it.

## The web client

The plain web client is embedded in the Host: three files in
[`src/RockBot.Host/ui/`](https://github.com/MarimerLLC/rockbot/tree/main/src/RockBot.Host/ui), plain
JavaScript with no build step. Open the Host in a browser (`http://127.0.0.1:5295/` with
Compose) and give it the token; it stays in the browser's local storage.

It chats (with the tool calls shown), lists threads (schedule sessions read-only), follows the
notification feed, and handles approvals, operations and questions, MCP sign-ins and usage. Its
Files tab browses the workspace and downloads files, such as Word documents and PDFs the agent
made: the sandbox has pandoc and Python libraries for Word, Excel, PowerPoint and PDF baked in,
since it has no internet to install them.

## The Blazor web UI

The new web UI ([`ui/RockBot.Ui`](https://github.com/MarimerLLC/rockbot/tree/main/ui/RockBot.Ui), Blazor Server, with v1's look) runs as the `ui` service at
`http://127.0.0.1:5290/`. It holds the Host's token itself, so the browser never sees it, and
asks for no sign-in unless you turn on `Auth__*`. It is being ported in stages; see the
[web UI plan](web-ui-plan.md) for what changes from v1 and how the port is laid out.

## The CLI

[`src/RockBot.Cli`](https://github.com/MarimerLLC/rockbot/tree/main/src/RockBot.Cli) is the `rockbot` command line: chat, notifications, approvals, operations and
sign-in. It reads `ROCKBOT_URL` (default `http://127.0.0.1:5295`) and `ROCKBOT_TOKEN`.

```bash
export ROCKBOT_TOKEN="<ROCKBOT_ACCESS_TOKEN from .env>"
dotnet run --project src/RockBot.Cli -- --thread demo                    # REPL
dotnet run --project src/RockBot.Cli -- --thread demo -p "Hello"         # one message
dotnet run --project src/RockBot.Cli -- --thread demo -p "Summarize" --attach report.pdf
dotnet run --project src/RockBot.Cli -- listen                           # notifications
dotnet run --project src/RockBot.Cli -- stop demo                        # stop demo's run
```

`--thread` picks the thread (session) id; `--model` picks the model alias for a new thread;
`--attach` uploads a file to the message; `--output jsonl` prints the raw AG-UI events, one per
line. The rest of the commands cover what the other pages describe:

- `rockbot approvals`, `approve`, `reject`, `rule` — [approvals](mcp-servers/approvals.md)
- `rockbot ops`, `cancel`, `answer` — [operations](mcp-servers/operations.md) and [questions](mcp-servers/questions.md)
- `rockbot signin`, `signout` — [OAuth sign-in](mcp-servers/oauth.md)
- `rockbot schedules`, `schedule pause/resume/update/cancel` — [schedules](schedules.md)
- `rockbot usage` — [usage](usage.md)

## Handing files to the agent

Both clients can also hand files to the agent: the web client's 📎 button and the CLI's
`--attach` upload files with `POST /workspace/uploads` (multipart, 50 MiB per file) and list
their workspace paths in the message's `attachments` forwardedProp, where the agent reads
them with its normal tools.

---
title: Clients
nav_order: 9
has_children: true
---

# Clients

RockBot comes with two clients: the web UI and the CLI. Any other
[AG-UI client](clients/ag-ui.md) can connect to the Host too. The CLI presents the Host's access token
(`ROCKBOT_ACCESS_TOKEN` from `.env`); the web UI holds the token itself, so your browser never
sees it.

## The web UI

The web UI ([`ui/RockBot.Ui`](https://github.com/MarimerLLC/rockbot/tree/main/ui/RockBot.Ui),
Blazor Server, with v1's look) runs as the `ui` service at `http://127.0.0.1:5290/`. It asks for
no sign-in unless you turn on `Auth__*`; see the [web UI plan](web-ui-plan.md) for what changed
from v1.

It chats (with the tool calls shown), lists conversations (schedule and agent sessions
read-only), follows the notification feed, and handles approvals, operations and questions, MCP
servers and their sign-ins, schedules and usage. Its Files panel browses the workspace and
downloads files, such as Word documents and PDFs the agent made: the sandbox has pandoc,
LibreOffice and Python libraries for Word, Excel, PowerPoint and PDF baked in, since it has no internet to
install them. The Host itself serves no page; it used to embed a plain JavaScript client, which
the web UI replaced.

### The Main chat

One conversation can be **Main**: the one every device opens. The Host keeps the choice, so there is
nothing to set per browser. To choose it, open a conversation and pick **Make this Main** in the More
menu; its history stays as it is, and it can be renamed freely. The same menu item stops it being
Main, and choosing another conversation moves it. Main can't be removed until another conversation
takes its place. While none is chosen, the UI opens the conversation the browser last had open.

- **Side topics** start with New, as before. While one is open, a bar under the header leads **Back to
  Main**. Reloading the page stays in the side topic; a new tab opens Main.
- **Feed items** (a schedule's briefing, a finished operation) also appear in Main, at the time they
  arrived, as cards that name the session they came from and open it. A long one is folded to its
  first line. They are only shown there: they start no run and are not part of the conversation. The
  agent hears of them with your next message, as it always did. The activity feed still lists them all.
  Those Main shows count as read; older ones it leaves out stay unread there.
- **Older messages** load on demand: a conversation opens with its newest 100, and **Show older
  messages** at the top brings the 100 before those.
- **Other devices**: a message sent from one device, and its reply, show in the others that have the
  conversation open, when the message is taken and when the reply is complete.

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

`--thread` picks the thread (session) id; without it, `chat` and `stop` use the
[Main conversation](clients/ag-ui.md#beyond-a-run), or `cli` when none is chosen.
`--model` sets the thread's model alias, which it then keeps, Main included; `--attach` uploads a file to the message;
`--output jsonl` prints the raw AG-UI events, one per line.
The rest of the commands cover what the other pages describe:

- `rockbot approvals`, `approve`, `reject`, `rule` — [approvals](mcp-servers/approvals.md)
- `rockbot ops`, `cancel`, `answer` — [operations](mcp-servers/operations.md) and [questions](mcp-servers/questions.md)
- `rockbot signin`, `signout` — [OAuth sign-in](mcp-servers/oauth.md)
- `rockbot runs`, `run send/stop` — [background runs](../README.md#background-runs)
- `rockbot schedules`, `schedule pause/resume/update/cancel` — [schedules](schedules.md)
- `rockbot usage` — [usage](usage.md)

## Handing files to the agent

Both clients can also hand files to the agent: the web UI's attach button and the CLI's
`--attach` upload files with `POST /workspace/uploads` (multipart, 50 MiB per file) and list
their workspace paths in the message's `attachments` forwardedProp, where the agent reads
them with its normal tools.

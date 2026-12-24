---
title: AG-UI clients
parent: Clients
nav_order: 1
---

# Connecting another AG-UI client

The Host speaks [AG-UI](https://docs.ag-ui.com/), an open protocol for agent front ends, so a
client that isn't RockBot's own can chat with the agent. RockBot's web UI and CLI use the same
endpoint. The samples below were run against a RockBot v2 Host with `@ag-ui/client` 1.0.7
(JavaScript) and `AGUI.Client` 1.0.1 (.NET).

## Address and sign-in

| | |
|---|---|
| Endpoint | `POST /agui` on the Host: `http://127.0.0.1:5295/agui` with [Docker Compose](../getting-started.md), or the `rockbothost-api` address on your tailnet with [Kubernetes](../deployment/kubernetes.md) |
| Header | `Authorization: Bearer <the Host's access token>`: `ROCKBOT_ACCESS_TOKEN` in `.env`, or `Host__AccessToken` in the `rockbot-v2-host` Secret |

The web UI's address doesn't serve `/agui`. Without the right token the Host answers 401.

**Keep the token on a server.** It opens the whole Host API, including approving calls and
reading the workspace, so don't put it in a web page. A page on another origin couldn't use it
anyway, because the Host sends no CORS headers. For a browser front end, have your own server call
the Host and add the token there, and put your own sign-in in front of it.

## JavaScript

After `npm install @ag-ui/client`, set `ROCKBOT_URL` (without `/agui`) and `ROCKBOT_TOKEN`, save
this as `chat.mjs` and run `node chat.mjs`:

```js
import { HttpAgent } from "@ag-ui/client";

const agent = new HttpAgent({
  url: `${process.env.ROCKBOT_URL}/agui`,
  headers: { Authorization: `Bearer ${process.env.ROCKBOT_TOKEN}` },
  threadId: "my-client",
});

agent.addMessage({ id: crypto.randomUUID(), role: "user", content: "Hello" });
await agent.runAgent({}, {
  onTextMessageContentEvent: ({ event }) => { process.stdout.write(event.delta); },
  onToolCallStartEvent: ({ event }) => { console.log(`[${event.toolCallName}]`); },
  onRunErrorEvent: ({ event }) => { console.error(event.message); },
});
```

## .NET

`AGUIChatClient` is an `IChatClient`, so it fits anything built on `Microsoft.Extensions.AI`.
`ConversationId` is the thread id. With the same two variables, save this as `chat.cs` and run
`dotnet run chat.cs`:

```csharp
#:package AGUI.Client@1.0.1
#:property PublishAot=false
using System.Net.Http.Headers;
using AGUI.Client;
using Microsoft.Extensions.AI;

var url = Environment.GetEnvironmentVariable("ROCKBOT_URL");
var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
http.DefaultRequestHeaders.Authorization =
    new AuthenticationHeaderValue("Bearer", Environment.GetEnvironmentVariable("ROCKBOT_TOKEN"));

IChatClient rockbot = new AGUIChatClient(new AGUIChatClientOptions(http, $"{url}/agui"));
var options = new ChatOptions { ConversationId = "my-dotnet-client" };
await foreach (var update in rockbot.GetStreamingResponseAsync("Hello", options))
    Console.Write(update.Text);
```

## What a run takes

The body is an AG-UI `RunAgentInput`. RockBot keeps the conversation itself, so it reads less of
the body than some agents do:

| Field | What RockBot does with it |
|---|---|
| `threadId` | Required. Names the conversation; a new id starts one, and any client that sends the same id continues it |
| `messages` | Only the text of the last user message is read; the Host has the rest. Earlier messages are ignored, so resending or editing them changes nothing. Images and other non-text parts next to text are dropped without an error; a message with no text and no attachments gets a 400 |
| `forwardedProps.model` | A model alias, for a new thread or to switch an existing one. An unknown alias gets a 400 that lists the configured ones |
| `forwardedProps.attachments` | Up to 20 workspace paths from `POST /workspace/uploads` (multipart; the paths are the reply's `files[].path`). This is how to send images and files |
| `tools`, `context`, `state`, `runId` | Ignored. The agent can't call tools the client defines, and the Host makes its own run id |

## What a run sends

A request the Host refuses gets an HTTP 400 with a JSON `error`, and no events. Otherwise the
response is a stream of server-sent events, each a `data:` line with one AG-UI event:

- `RUN_STARTED` first, and `RUN_FINISHED` or `RUN_ERROR` last. If the run fails
  before it starts, `RUN_ERROR` is the only event.
- `TEXT_MESSAGE_START`, `TEXT_MESSAGE_CONTENT` and `TEXT_MESSAGE_END`.
- `TOOL_CALL_START`, `TOOL_CALL_ARGS`, `TOOL_CALL_END` and `TOOL_CALL_RESULT`. The agent runs its
  own tools; the client only shows them.
- `CUSTOM` events, which a client may ignore: `rockbot.stopped` (`reason`: the user or a limit
  ended the run) and `rockbot.model_fallback` (`from`, `to`, `reason`: another model answered).

There are no state, snapshot or interrupt events. A message sent while the thread is working joins
that run, and its stream carries the run from there on.

**Closing the connection doesn't stop the run.** The agent finishes its work, and the reply is in
the thread's history. To stop it, call the cancel endpoint below.

## Beyond a run

Chatting needs only `POST /agui`. These endpoints are RockBot's own, and take the same token:

| Endpoint | What it does |
|---|---|
| `GET /agui/threads` | Lists conversations and the model aliases. `?limit=` takes up to 500 (default 100) |
| `GET /agui/threads/{id}/messages` | A conversation's text history: `seq`, `role`, `text`, `at` |
| `POST /agui/threads/{id}/cancel` | Stops the run the thread is working on |
| `PATCH /agui/threads/{id}` | Sets its title, `{"title": "..."}`; null clears it, and the next message gives it an [automatic one](../models.md#conversation-titles) |
| `DELETE /agui/threads/{id}` | Archives it; 409 while it is working or an active schedule owns it |
| `GET /agui/notify` | The notification feed, a stream that stays open |

In the text history, a `user` message that starts with `[Event: kind]` is an event the conversation
took, not the user's words, so show it differently (the web UI folds it). Kind `activity` lists what
reached the feed from other sessions since the user last wrote there; it sits just before their message.

A run's stream carries only that run. Replies from [schedules](../schedules.md), and to events
such as a finished background operation, come on the feed as `rockbot.notification` custom events.
Reconnect with the last event id you saw, in `Last-Event-ID` or `?after=`, and the feed replays
what you missed.

[Approvals](../mcp-servers/approvals.md) and [questions](../mcp-servers/questions.md) aren't AG-UI
events either, so a standard client won't prompt for them. Answer them in the web UI or the CLI.

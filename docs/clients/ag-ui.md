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
| `messages` | Only the last user message is read; the Host has the rest. Earlier messages are ignored, so resending or editing them changes nothing. Its text parts are joined with line breaks, and its files become attachments ([below](#images-and-files)). A message with no text and no files gets a 400 |
| `forwardedProps.model` | A model alias, for a new thread or to switch an existing one. An unknown alias gets a 400 that lists the configured ones |
| `forwardedProps.attachments` | Workspace paths from `POST /workspace/uploads` (multipart; the paths are the reply's `files[].path`) |
| `tools`, `context`, `state`, `runId` | Ignored. The agent can't call tools the client defines, and the Host makes its own run id |

### Images and files

An `image`, `audio`, `video` or `document` part with a `data` source (base64) is stored in the
workspace as an upload, and the agent reads it from there:

```json
{
  "role": "user",
  "content": [
    { "type": "text", "text": "What is in this picture?" },
    {
      "type": "image",
      "source": { "type": "data", "value": "<base64>", "mimeType": "image/png" },
      "metadata": { "filename": "kitchen.png" }
    }
  ]
}
```

`metadata.filename` is optional; without it the file is named for its part, such as `image.png`.
The Host doesn't fetch files, so a part with a `url` or `file` source gets a 400.

One message takes up to 20 files, counting those in `forwardedProps.attachments`. Each can be up to
50 MiB (`Host:MaxUploadBytes`), and the whole body up to twice that; over either is a 413. Clients
resend earlier messages with their files, so for large files or long conversations,
`POST /workspace/uploads` and `forwardedProps.attachments` keep the body small.

## What a run sends

A request the Host refuses gets an HTTP 400 (or 413) with a JSON `error`, and no events. Otherwise the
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
| `GET /agui/threads` | Lists conversations and the model aliases, and `main`: the Main conversation's id or null. Main comes first, then the most recently active. `?limit=` takes up to 500 (default 100) |
| `GET /agui/threads/{id}/messages` | A conversation's text history: `seq`, `role`, `text`, `at`. `?limit=` (clamped 1..500) takes the newest `limit` messages the history shows — tool messages and messages without text don't count — and `?before=` a sequence: only those before it; both oldest first. With neither parameter, the whole history |
| `POST /agui/threads/{id}/cancel` | Stops the run the thread is working on |
| `PATCH /agui/threads/{id}` | Sets its title, `{"title": "..."}`; null clears it, and the next message gives it an [automatic one](../models.md#conversation-titles) |
| `PUT /agui/threads/{id}/main` | Makes it the Main conversation, the one the clients default to; no body, 204. 404 unknown; 409 for an archived conversation, or one that isn't the user's (a schedule's session) |
| `DELETE /agui/threads/{id}/main` | It is no longer Main, 204; when another conversation is Main, nothing changes |
| `DELETE /agui/threads/{id}` | Archives it; 409 while it is working, an active schedule owns it, or it is the Main conversation |
| `GET /agui/notify` | The notification feed, a stream that stays open. `?threads=true` also sends `rockbot.thread` custom events, below |
| `GET /agui/notifications?from=&to=&limit=` | The stored feed items, oldest first: `id`, `sessionId`, `runId`, `kind`, `text`, `at`, as the `rockbot.notification` events carry them. `from` is required; `to` and `limit` (clamped 1..500, default 200) narrow to the newest `limit` |
| `GET /runs` | Lists background runs, whoever started them. `?all=true` takes the finished ones too; `?limit=` is clamped 1..200 (default 50) |
| `POST /runs/{id}/stop` | Stops a background run, answering `{"stopped": true}`, or false when it had already finished; the session that started it hears of the stop as an event |
| `POST /runs/{id}/messages` | Sends a background run `{"message": "..."}`, whoever started it, and answers `{"state": "working" \| "queued" \| "restarted"}`: it takes the message at its next model step, when it starts, or runs again on its history. Its outcome still goes to the session that started it. 400 for a blank message, 409 while the run is stopping or too many runs would wait |

In the text history, a `user` message that starts with `[Event: kind]` is an event the conversation
took, not the user's words, so show it differently (the web UI folds it). Kind `activity` lists what
reached the feed from other sessions since the user last wrote there; it sits just before their message.

A run's stream carries only that run. Replies from [schedules](../schedules.md), and to events
such as a finished background operation, come on the feed as `rockbot.notification` custom events.
Reconnect with the last event id you saw, in `Last-Event-ID` or `?after=`, and the feed replays
what you missed.

One conversation can be **Main**, the one RockBot's own clients open by default: `GET /agui/threads` carries
its id as `main` (null when there is none), and `PUT`/`DELETE /agui/threads/{id}/main` sets or
clears it. Archiving the Main conversation is refused until another one is Main.

With `?threads=true`, `GET /agui/notify` also sends a `rockbot.thread` custom event
for the user's own conversations when a run takes a message (`value.kind` is `input`) and when it ends
(`end`), with `value.threadId` and `value.runId` (empty when the conversation failed outside a run), so a second device sees what was sent from the first:
it reads the history again. These events carry no id, so `Last-Event-ID` stays the
feed's. Without `?threads=true` the stream is only the notifications.

[Approvals](../mcp-servers/approvals.md) and [questions](../mcp-servers/questions.md) aren't AG-UI
events either, so a standard client won't prompt for them. Answer them in the web UI or the CLI.

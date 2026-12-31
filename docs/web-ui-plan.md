---
title: Web UI plan
parent: Project history
nav_order: 9
---

# Web UI plan: RockBot v1's Blazor UI on v2's AG-UI Host

Decision (Rocky, 2026-12-17, with the v2 swap): v2's main web UI is RockBot v1's Blazor Server
UI, moved onto v2's Host. The plain client in `src/RockBot.Host/ui/` stays as a small fallback
console until the Blazor UI has parity; whether to drop it then is a later call.

Retired (Rocky, 2026-12-21): with parity reached, the plain client is removed and the Blazor UI
takes over the Host's old address; the Host keeps `/mcp-oauth` there and gets its own address for
the CLI (see `deploy/k8s/50-ingress.yaml`).

## What changes from v1

v1's Blazor app talks to the agent over RabbitMQ through `RockBot.UserProxy`, and its
`ChatState` models v1's bus events (subagents, wisps, workers, introspection). None of that
exists in v2. v2's Host speaks AG-UI and plain HTTP:

| Host endpoint | What the UI uses it for |
| --- | --- |
| `POST /agui` (SSE) | a run: text, tool calls and results, `rockbot.stopped` |
| `GET /agui/threads`, `/agui/threads/{id}/messages` | thread list and history |
| `POST /agui/threads/{id}/cancel` | Stop: stops the run the thread is working on (#988) |
| `PATCH /agui/threads/{id}` | Rename a conversation: sets or clears its title (the picker labels threads with their title, the id while they have none) |
| `DELETE /agui/threads/{id}` | Remove a conversation: the Host archives it — it leaves the picker, nothing is deleted; 409 while its run is working or an active schedule owns it, and the header's pencil and trash buttons show that |
| `GET /agui/notify` (SSE, `Last-Event-ID`) | the feed: `rockbot.notification` (schedules, watches, finished operations, event runs) |
| `/approvals`, `/approvals/proposals`, `/approvals/rules` | waiting calls, approve (once or `repeatMinutes`), reject, rule proposals |
| `/operations`, `/operations/{id}/cancel|answer` | MCP tasks, A2A tasks, watches, questions |
| `/runs`, `/runs/{id}/stop`, `/runs/{id}/messages` | every background run, whichever session started it: list them, stop one and send one a message (the Operations panel) |
| `/mcp/signin`, `/mcp/signout` | OAuth sign-in to MCP servers |
| `/workspace/files`, `/workspace/download` | Files tab and previews |
| `POST /workspace/uploads` | attaching files to a message |
| `/usage` | usage and spend |
| `/saved`, `/saved/{id}` | saved responses: list, save (`PUT`, the client picks the id), delete |

So the port keeps v1's look and components and replaces its plumbing: a new UI-side state
model fed by AG-UI and HTTP, not v1's `ChatState`.

## Shape

- New project `ui/RockBot.Ui` (Blazor Server, interactive server components). Not under the
  ~6,000-line budget: like `servers/`, it lives outside `src/` as a separate service and `scripts/loc.sh` reports
  it on its own line. It holds **no** model or MCP key. It holds the Host access token in its
  own configuration, so the browser never sees it, the same as v1's Blazor held RabbitMQ
  credentials.
- Sign-in: v1's auth (`Auth:Enabled`, Google with an allowlist) comes over unchanged; off by
  default for a deployment behind a private network.
- Ported, with `// Ported from MarimerLLC/rockbot <path> at <commit>.` headers: `tokens.css`,
  `app.css` (trimmed to what is used), `chat.js`, `RbIcon`, `ActivityIcon`, `ConnectionPill`,
  `AttachmentList`, `SafeMarkdownRenderer` (HtmlSanitizer + Markdig), `McpFormFields` +
  `McpQuestionFormModel` (questions), `PendingActionCard` + `ApprovalEditModel` (approvals),
  `McpSignInBanner`, the Auth folder.
- Not ported: `BlazorUserFrontend`, `ChatState` (replaced), `AgentInfoDialog` (v1 introspection;
  v2 has `/usage` and server status instead), wisp and subagent views (no such things in v2;
  `spawn` children show as runs in their own sessions).
- Inline results: images, SVG and HTML from the workspace render inline in a sandboxed iframe
  (`sandbox allow-scripts`, opaque origin, served with a CSP), as v1 did for attachments; the
  Files tab previews the same types.
- Attaching files: upload with `POST /workspace/uploads` and send the returned paths as
  `forwardedProps.attachments` of the run, as the plain client does; the agent reads the
  files with its normal tools.
- Deploy: `ui/RockBot.Ui/Dockerfile`, image `rockbot-ui`, a Compose service, and
  `deploy/k8s/24-ui.yaml` with a NetworkPolicy (ingress from the tailscale namespace, egress to
  the Host only). The release workflow pushes `rockbot-ui` too.

## Stages (one PR each, code-reviewed, CI green)

1. **UI.1 Skeleton.** Project, layout and design tokens, auth, a `HostClient` (token from
   config), thread list and history (read-only), Dockerfile, Compose service, k8s manifest,
   release workflow entry, loc.sh line.
2. **UI.2 Chat.** Send with `POST /agui`, stream text and tool calls, stop, model picker
   (`forwardedProps.model`), Markdown rendering, inline images/SVG/HTML, new thread.
3. **UI.3 Feed.** `/agui/notify` with `Last-Event-ID` resume; notifications fold into the open
   chat when they belong to it (as the plain client does) and show in an activity panel
   otherwise; connection pill.
4. **UI.4 Approvals, questions, operations, sign-in.** Inline approval cards (approve once,
   approve for N minutes, reject with a reason), proposals accept/dismiss, rules list; question
   forms; operations list with cancel; MCP sign-in banner.
5. **UI.5 Files and usage; parity check.** Files tab with previews and download, usage view;
   a side-by-side check against the plain client's tabs; live deploy behind its own ingress.
   UI.5b (rockbot issue #988) added the v1 extras: composer attachments (uploaded to the Host,
   sent as `forwardedProps.attachments`), a Simple/Detailed view toggle, a per-thread
   transcript cache and saved responses (at first browser-local; now kept by the Host and
   shared by every device). Thumbs up/down and plan display are left
   out on purpose: v2 has nowhere to record feedback and no plan tool.

Each stage is checked live against a local Compose stack (Playwright, headless) before merge.

## Open for later

- Push and phone: unchanged (ntfy from the bridge).

# MCP Bridge Design

## Overview

The MCP Bridge owns RockBot's connections to MCP servers. It runs as `McpBridgeService`, a hosted service inside the RockBot.Agent process (`src/RockBot.Agent/McpBridge/`); there is no separate bridge deployable. The agent side (`RockBot.Tools.Mcp`, registered with `AddMcpToolProxy`) still talks to it only through the message bus, so the topics below are the contract between the two halves.

## Architecture

```
Agent side                McpBridgeService (same process)
    │                           │
    │  ToolInvokeRequest        │
    │  topic: tool.invoke.mcp   │
    │ ─────────────────────────>│
    │                           │──> MCP Server (HTTP/SSE)
    │                           │<── CallToolResult
    │  ToolInvokeResponse       │
    │  topic: tool.result.{agent}│
    │ <─────────────────────────│
```

Each agent process hosts its own bridge, scoped to that agent's `mcp.json`. The bridge is not shared across agents.

## Message Flow

### Tool Discovery

1. Bridge starts and reads `mcp.json` (`McpBridge:ConfigPath`), seeding any `McpBridge:DefaultServers` entries
2. Connects to each configured MCP server
3. Lists its tools, prompts and resources, applies allow/deny filters, and writes an LLM summary of the server
4. Publishes `McpServersIndexed` on `tool.meta.mcp.{agentName}`
5. The agent's `McpServersIndexedHandler` updates `McpServerIndex`. On the first message it registers the eight `mcp_*` management tools in `IToolRegistry` (plus `mcp_find_tools` when a tier is `Lazy` or `Pinned`), and `McpWrapperCatalog` reconciles the typed tools. On every message it keeps `mcp_answer` registered while a server hands questions back, and `mcp_cancel_task` while a server runs background tasks. Downstream tools are not registered under their bare names.

### Tool Invocation

1. LLM calls a typed `{server}__{tool}` tool or `mcp_invoke_tool`
2. `McpManagementExecutor.InvokeDownstreamAsync` hands it to `McpToolProxy`, which publishes `ToolInvokeRequest` to `tool.invoke.mcp` with the server in the `rb-mcp-server` header
3. Bridge receives request, routes to correct MCP server
4. Bridge publishes `ToolInvokeResponse` (or `ToolError`) to `tool.result.{agentName}`
5. The proxy matches the response by correlation id; it passes through `McpRecoveryExecutor` and returns to the LLM as `tool_result`

### Invoke pre-checks and error hints

The bridge answers mistakes it can prove itself, with the real names, so the model can correct the call on its next attempt (`McpCallDiagnostics`, ported from mcp-aggregator PRs #29, #36, #42 and #51):

- **Unknown server.** The error lists the registered servers. A registered server whose connection is down gets a separate "not reachable right now" message.
- **Unknown tool.** Only tools the server lists *after* the operator's `allowedTools`/`deniedTools` filter may be called. Any other name is refused before reaching the downstream, with the available names. That also means a filtered-out tool can't be called by name. On a miss against the cached list the bridge re-lists once, so a tool added since the last connect still goes through.
- **Unknown prompt / missing required prompt arguments.** These are refused before reaching the downstream, with the prompt names or the full argument signature.
- **A downstream protocol rejection** (`-32602` invalid params, `-32601` method not found). The server answered, so the connection is alive: the error goes back to the model without the reconnect-and-retry that other exceptions get.

When a call fails, a hint is appended **only on positive evidence**:

1. **Missing required keys or unrecognised keys.** The hint lists them, together with the keys sent and the input schema. A missing field the downstream already named in words recovery understands is left to `McpRecoveryExecutor`.
2. **A top-level value whose JSON type contradicts the declared `type`.** For example: "Parameter 'to' is declared as array but you sent a string."
3. **A narrow validation phrase from another SDK** (`Invalid arguments for tool`, `-32602`, `validation error for`). The schema is attached without a type claim.
4. **The C# SDK's detail-free `An error occurred invoking '<tool>'.`** This gets a hedged note: the problem is either in a nested value or format, or on the server's side.

Any other failure on schema-valid arguments comes back unchanged. A hint that blames the arguments for a server-side failure sends the model hunting for a bug that doesn't exist (mcp-aggregator#50).

### Typed wrapper tools (`{server}__{tool}`)

Issue #420, ported from mcp-aggregator PR #42.

**Mode.** `McpBridge:WrapperMode` (Helm `agent.mcpWrapperMode`) chooses how downstream tools are offered, and `McpBridge:WrapperModeByTier:{Low|Balanced|High}` (Helm `agent.mcpWrapperModeByTier`) overrides it per model tier. See [Per-tier modes](#per-tier-modes-and-pinned-servers) below.
- `Off`: the eight `mcp_*` management tools only.
- `Eager`: `McpWrapperCatalog` also registers one typed tool per downstream tool.
- `Lazy`: the same typed tools, but only in the sessions that search for them. See [Lazy typed tools](#lazy-typed-tools-mcp_find_tools) below.
- `Pinned` (default): lazy, plus every typed tool of a server the session has called.

The aggregator measured typed tools at 90–100% first-call success for small models, against 10–25% through `invoke_tool`. #613 measured the modes on RockBot's own tiers; see [Per-tier modes](#per-tier-modes-and-pinned-servers).

**Naming.**
- Names are `{server}__{tool}`. Each part is sanitised to `[A-Za-z0-9_-]`, the strictest charset the LLM providers accept. That is narrower than MCP's charset, so `.` becomes `-`.
- Names are never truncated. A name over 64 characters isn't registered, and the tool stays reachable through `mcp_invoke_tool`.
- Routing uses the server and tool stored with the registration (`ToolRegistration.DownstreamName`), never a parse of the name.

**Registration.** Each wrapper gets:
- the downstream input schema as its parameter schema, unchanged;
- the description `[server] <downstream description>`;
- source `mcp:{server}`.

The catalog reconciles on every `McpServersIndexed`:
- new tools are registered;
- vanished tools, or tools whose fingerprint (description plus canonical schema) moved, are replaced;
- unchanged tools keep their registration.

**Collisions.**
- The server prefix keeps same-named tools on different servers apart.
- Two tools on one server that sanitise to the same name: the first is kept.
- A wrapper never displaces a tool registered by anything else.
- Operator-denied tools never get a wrapper, because the bridge's tool list is already filtered.

**One call path.**
- A wrapper call checks for missing required keys first. If any are missing, it returns them with the schema, without calling the downstream. Nothing else is checked.
- It then takes exactly the path `mcp_invoke_tool` takes (`McpManagementExecutor.InvokeDownstreamAsync`): proxy, bridge (guards, attachments, elicitation, timeouts, reconnect-and-retry, error hints), then recovery.
- Calls are counted in `rockbot.mcp.tool.invocations`, tagged `via=wrapper|invoke_tool`.
- `mcp_invoke_tool` stays available as the escape hatch.

**Profiles, workers and wisps.**
- Every tool profile admits wrappers, the same profiles that admit `mcp_invoke_tool`.
- A worker's `tools_allow` narrows wrappers through their dotted `{server}.{tool}` form, so `"calendar-mcp.*"` admits that server's typed tools.
- Wisp `Direct/Mcp` steps keep routing through `mcp_invoke_tool`. `McpStepValidator` finds a wrapper's schema by its `DownstreamName`.

### Lazy typed tools (`mcp_find_tools`)

Issue #612, ported from mcp-aggregator PR #42's lazy mode. Eager mode puts every downstream tool in every prompt. Lazy mode keeps the baseline to the `mcp_*` tools and adds a typed tool only to the session that asked for it. The aggregator measured the trade-off: mid-tier models used 7.6k input tokens per task lazy, against 4.3k eager and 10.3k through `invoke_tool`. Weak models drop more calls on the extra discovery step (gpt-4.1-nano: 60% lazy, 90% eager). #613 measures this on RockBot's tiers.

**Indexing.** `McpWrapperCatalog` builds the same wrappers it would in eager mode, under the same naming and collision rules, but does not register them in `IToolRegistry`. The registry is global, and one session's search must not grow every other session's context. That is why the aggregator rejected process-wide activation.

**Activation.** A session activates typed tools in three ways:
- **`mcp_find_tools(query, limit=10)`** ranks typed tools with the aggregator's scoring (`McpToolSearch`). An exact match of the whole query against the typed or tool name scores +1000. Each query token then scores +80 if it equals a tool-name token, else +50 if it is inside the tool name, else +30 if it is inside the typed name. Each token also adds +10 if the description has it and +5 if the server's name, display name or summary does. Every match comes back with its typed name, server, `serverId`, tool name, description, full `inputSchema` and an `activated` flag, and is activated. There is no "schemas without activating" variant: a schema the model can't call by name is `invoke_tool` with extra steps.
- **`mcp_get_service_details(server)`** activates that server's typed tools. With `tool_name`, it activates just that one.
- **A call by typed name** to a valid tool the list doesn't hold (a name from a skill or from memory) runs it and activates it. It does not answer "unknown tool".

`mcp_find_tools` also ranks typed prompt tools with the same scoring, the prompt name standing in for the tool name, and returns them in a separate `prompts` list (omitted when empty) with the same `limit`. They are activated like tools; see [Prompts](#typed-prompt-tools-server__prompt-prompt).

`mcp_find_tools` is registered when any tier's mode is `Lazy` or `Pinned`, under source `mcp:management`, so every profile that has the gateway has it. Runs in an `Off` or `Eager` tier drop it (see [Per-tier modes](#per-tier-modes-and-pinned-servers)).

**Scope and lifetime.** `McpTypedToolSurface` holds the activations, keyed by the tool session id that the run's registry tools carry. That id is the one their executors see: `session/{id}` for a conversation, or the subagent's, worker's or wisp's own namespace.
- Activations last for the session, up to `McpBridge:MaxActivatedToolsPerSession` (default 40). Beyond that, the oldest is dropped. Re-activating a tool keeps its place, so the tool list's order, and the provider's prompt cache, stay stable.
- A session's activations are dropped after `McpBridge:ActivationIdleTimeout` (default 12h) without use.
- When a server is removed, or a tool's fingerprint or server id changes, the catalog evicts that tool from every session. The next search activates it again, with its new schema.

**Taking effect within the turn.** The tool array is built once per message, so activations reach a run through `AgentLoopRunner`, the single LLM entry point:
- `RunAsync` sets the surface as an ambient context (`TypedToolSurfaceContext`) and adds the session's earlier activations to the run's tool list.
- On the native path, `TypedToolSurfaceChatClient` sits directly under `RockBotFunctionInvokingChatClient`. Before each request, it adds the tools activated since the last one. After each response, it resolves calls to typed tools the list doesn't hold. Both mutate the `ChatOptions` the function-invoking loop dispatches against. `FunctionInvokingChatClient` (M.E.AI 10.x) looks tools up in `options.Tools` live at every dispatch, so a tool added there is callable in the same loop.
- The text-based loop does the same before each request and at its tool lookups.

An added tool carries the same tool session id as the run's other registry tools (`ISessionBoundTool`), and is wrapped like the `mcp_find_tools` entry in the list (for example, with `ChunkingAIFunction`). A run whose tool list has no `mcp_find_tools` never gains typed tools this way. That keeps profiles that leave out the gateway closed.

**Workers.** A worker's `tools_allow` doesn't gate lazy activations, because workers always keep the gateway and could reach the same tool through `mcp_invoke_tool`.

**Hints.** With typed tools on, `ServiceSearchIndex` sets an MCP candidate's top items to the typed names that best fit the query. It falls back to the server's first tools. So the per-turn service hints and `search_known_services` name typed tools. The completion re-prompt does the same:
- its service hints name typed tools, and in lazy mode activate them first;
- its capability-denial nudge points to `mcp_find_tools` (lazy) or to typed tools (eager), not to `mcp_invoke_tool`.

`search_known_services` stays the per-service router across MCP servers and A2A agents. `mcp_find_tools` is the per-tool search within MCP.

### Typed prompt tools (`{server}__{prompt}-prompt`)

Issue #616, porting mcp-aggregator#43 for a host. Downstream prompts were reachable only through `mcp_get_prompt(server_name, prompt_name, arguments)`, the untyped nested-argument shape #420 removed for tools. The aggregator kept prompts out of its tool list because Claude Desktop shows them in a picker; RockBot has no picker, its LLM is the only caller, and lazy activation keeps the tool count down.

- **Only lazy and pinned.** `McpWrapperCatalog` builds a prompt tool per downstream prompt when some tier is `Lazy` or `Pinned`; with every tier `Off` or `Eager` there are none. They are never registered in `IToolRegistry`.
- **Naming.** `McpWrapperNaming.ForPrompt`: `{server}__{prompt}` plus `-prompt`, so a tool and a prompt of the same name stay distinct. A name over 64 characters, one that duplicates another prompt on the server, one that is already a typed tool's, or one that is already a registry tool is skipped with one log line; the prompt stays reachable through `mcp_get_prompt`.
- **Kept apart from tools.** Prompt tools live in their own maps. `Wrappers`, `WrappersFor`, `TryGet` and `IMcpToolDirectory` stay tools-only, so a pinned server never brings in its prompts and a wisp step never resolves a prompt as a tool.
- **Schema and fingerprint.** The input schema is built from the prompt's arguments: a string property per argument (with its description) and the required ones listed. `McpSurfaceFingerprint.Prompt` hashes the name, description and each argument's name, description and required flag. A changed fingerprint, a changed server id or a removed server evicts the prompt tool from every session, as for tools. The schemas come from `ToolSchemaCache`, which keeps each server's prompts from the same details round trip as its tools.
- **Activation.** Only `mcp_find_tools` and a call by typed name. Prompt tools share `MaxActivatedToolsPerSession` with typed tools. `mcp_get_service_details` lists each prompt with its `typedName` in an activating run, but listing never activates.
- **Calls.** `McpPromptWrapperExecutor` checks the required arguments against the built schema and refuses before the downstream call, naming what is missing. It drops null arguments and passes the rest as strings (a non-string value as its JSON text), then takes `McpManagementExecutor.GetPromptDownstreamAsync`, the path `mcp_get_prompt` takes. Both are counted on `rockbot.mcp.prompt.invocations`, tagged `via` = `get_prompt` or `prompt_wrapper`. The result is the prompt's messages as JSON, which the model then follows.

### Resources

Issue #617, porting the client side of mcp-aggregator#46. Downstream resources were invisible: nothing listed or read them, and resource blocks in tool results became placeholders.

- **Discovery.** On connect and on every surface refresh the bridge lists a server's resources and resource templates (`ConnectedServer.DownstreamResources` / `DownstreamResourceTemplates`). A server without the `resources` capability, or one answering method-not-found to either list, has none; that's logged at Debug only. Any other failure keeps the previous lists and makes the server fingerprint unknown, as for prompts. `notifications/resources/list_changed` queues the same debounced refresh as tools and prompts. Resource subscriptions are separate: see "Resource watches (subscriptions)".
- **Summary.** `McpServerSummary.ResourceCount` and `ResourceNames` count resources plus templates; `mcp_list_services` shows them only for a server that has any, and `mcp_get_service_details` adds one line pointing at `mcp_list_resources`. The summary prompt lists up to 10.
- **`mcp_list_resources(server_name)`** answers from the cached lists, with no downstream call.
- **`mcp_read_resource(server_name, uri)`** takes the server's own URI, any template expanded. The read is always tried, since servers may serve URIs they don't list. When the server rejects a URI that matches no declared resource or template, the error lists the declared URIs and templates (up to 50) and keeps the server's message. A declared URI's rejection is passed through unchanged. Matching is exact first, then templates, with `McpResourceUriTemplate`'s best-effort RFC 6570 regex (ported from the aggregator). A read gets the prompt budget and one reconnect-and-retry on a broken connection; a protocol error isn't retried. Counted on `rockbot.mcp.resource.reads`.
- **Content.** Text up to `McpBridge:ResourceInlineTextLimit` (default 32,000 characters) is returned inline. Blobs and longer text go to the shared attachments volume through `BinaryResponseCapture.SaveAsync`, and the result carries `path`, `name`, `size`, `mimeType` and a note instead, never base64.
- **Resource blocks in tool results.** Binary capture saves an embedded blob resource like an image block (its descriptor also names the `uri`). `McpToolExecutor.MapContentBlocks` turns an embedded text resource into `[resource {uri} ({mime})]` plus its text, a blob that wasn't captured into a one-line description, and a `resource_link` into `[resource link] {title}: {uri} (...). Read it with mcp_read_resource(server_name: "...", uri: "...")`. All are text blocks, so they stay in the result's text and in working-memory chunking.
- **Fingerprint.** `McpSurfaceFingerprint.Server` appends a resource section (kind, URI or template, name, title, description, MIME type, size) only when the server lists any, so a server without resources keeps the fingerprint it had before #617, and upgrading marks no `mcp/{server}` skill stale.

### Per-tier modes and pinned servers

Issue #613. The right surface depends on the model: a weak model gets typed tools wrong less often when they are all in front of it, while a strong one handles the discovery step and saves the context. RockBot routes each message to a tier, so the mode follows the tier.

**Defaults.** Every tier defaults to `Pinned`. The measurement is in [docs/measurements/2026-10-07-mcp-wrapper-modes.md](../docs/measurements/2026-10-07-mcp-wrapper-modes.md):
- Pinned matched or beat lazy on every tier.
- Eager was the most accurate and the cheapest, but every typed tool goes in every request. The main agent's own 56 tools plus production's 92 typed tools would break the providers' 128-tool cap.
- Off was the least reliable and the most expensive.

**Configuration.** `McpToolSurfaceOptions.ModeFor(tier)` is `WrapperModeByTier[tier]`, else `WrapperMode`. The registry is global, so it holds what any tier needs:
- typed tools are indexed when any tier is not `Off`;
- they are registered in `IToolRegistry` when any tier is `Eager`, so `tools_allow`, tool profiles and the worker and wisp registry lookups keep working unchanged;
- `mcp_find_tools` is registered when any tier is `Lazy` or `Pinned`.

**Per-run shaping.** `AgentLoopRunner.RunAsync` already knows the run's tier. It makes the tier's mode ambient (`TypedToolSurfaceContext.Set(surface, tier)`), and `TypedToolSurfaceContext.Shape` fits the run's tool list to it before anything else:

| Run's mode | Dropped from the list | Then |
|---|---|---|
| `Off` | registered typed tools and `mcp_find_tools` | — |
| `Eager` | `mcp_find_tools` | — |
| `Lazy` / `Pinned` | registered typed tools | the session's activations join, as above |

The re-prompt hints, the capability-denial nudge, `ServiceSearchIndex`'s typed top items and the "now callable" note in `mcp_get_service_details` read the run's mode, not a global one. Activations are recorded whenever some tier activates, so a session that moves between tiers keeps them.

**Pinned servers.** In `Pinned`, a session that calls one of a server's tools — typed or through `mcp_invoke_tool`, successfully or not — keeps every typed tool of that server in its list from the next request on. It targets the case lazy mode handles worst: a conversation that goes back to the same server for a different tool, where lazy needs another search.
- `McpManagementExecutor.InvokeDownstreamAsync`, the one downstream path, calls `McpTypedToolSurface.Pin` after every call. Pins are recorded only when some tier is pinned, and only for a server with typed tools, so an invented server name can't push a real one out.
- A session keeps its `McpBridge:MaxPinnedServersPerSession` (default 3) most recently called servers. Pinned tools come after the session's activations, in the server's order, so the list grows at the end and the prompt cache holds.
- Pinned tools share the activations' budget (`MaxActivatedToolsPerSession`, default 40). The activations come first, then the most recently called server's tools, then the next server's, until the budget is spent.
- Whatever the mode, typed tools join a run's list only while it holds at most `McpBridge:MaxToolsPerRequest` tools (default 120). OpenAI and Azure reject a request with more than 128 tools, and the loop appends its plan tools after the typed ones.
- Pins share the activations' lifetime: they go with the session after `ActivationIdleTimeout`, and a removed server's tools drop out because the list is rebuilt from the catalog each time.

### Orientation and server instructions

Issue #614, ported from mcp-aggregator#48.

- **Orientation.** Every run whose tool list holds an MCP tool carries a short orientation: `AgentLoopRunner.EnsureMcpOrientation` inserts it as a system message right after the system prompt, from `ITypedToolSurface.Orientation(mode)`. `McpOrientation` builds one fixed text per mode, so the prompt-cache prefix holds within a tier. It covers what MCP servers are for, the `{server}__{tool}` naming, the mode's workflow, the `mcp/{server}` skill to read first and the `mcp_invoke_tool` escape hatch, and stays under 2,000 characters (test-enforced). It repeats nothing the tool schemas already say.
- **Full reference.** The `mcp` tool guide (`McpToolSkillProvider`), fetched with `get_tool_guide`.
- **Server instructions.** A downstream server's own `instructions` are capped by `McpInstructionsCap`: 4,000 characters in `mcp_get_service_details` output (2,000 until #778, which hid the scheduler's paragraph on watching), 8,000 in the prompt that writes the server's summary. Longer text is cut on a line boundary and ends with an explicit `[Server instructions truncated: N of M characters shown. ...]` marker, never a silent cut. The marker names the server's guide-like tools, if it has any, as the way to the rest.

### Skill freshness

Issue #615, ported from mcp-aggregator#47 (and its fixes in aggregator#41).

- **Baseline.** A content write to an `mcp/{server}` or `mcp/{server}/*` skill records a `SkillSurfaceBaseline` on the skill: server name and id, the stage-2 surface fingerprint, the server's `serverInfo.version`, the identity hash and a timestamp. The writes that do this are the agent's `save_skill` and `edit_skill`, repair tickets (`SkillBodyApplier`) and the dream refresh pass. Other writes carry the existing baseline: `get_skill` touches, summary regeneration, and dream merge or optimize (which keeps the oldest source baseline, or none if any source had none).
- **No baseline from a failed read.** If the server isn't connected or its fingerprint is null, no baseline is stored, and `save_skill` / `edit_skill` say so in their result. The old baseline is cleared rather than kept.
- **Evaluation** (`McpSkillFreshness`) runs against the agent's `McpServerIndex`. It returns `unknown` when there is no baseline (every skill written before #615) or the server's surface can't be read. It returns `stale` when the recorded and current versions differ, when the fingerprints differ, or when the name now belongs to a different server (different id and identity). Otherwise it returns `fresh`. A baseline whose server is gone, but whose id or identity hash is live under another name, is `renamed`.
- **Marker.** `McpServerSkillFormatter` puts `[stale: {server}'s tool surface changed since this skill was written; trust the schema above where they disagree]` under the header of each stale skill it injects. It does this both in `mcp_get_service_details` and in schema-error recovery. Unknown skills are not marked.
- **Renames.** `mcp_list_services` lists renamed skills on the server's row as `skillsWrittenUnderPreviousName`.
- **Wire.** `McpServerSummary` carries `Version` and `IdentityHash`, the first 16 hex characters of the SHA-256 of `CanonicalIdentity()`. The identity includes env vars and headers, so only the hash travels.
- **Refresh.** The dream service's MCP skill refresh pass rewrites up to `Dream:McpSkillRefreshMaxPerCycle` stale skills per cycle against the live schemas, then records a new baseline. See `docs/dream-service.md`.
- **Tool defaults.** `FileToolDefaultsProvider` ignores a `tool-defaults/{server}.json` entry for a field the tool's current schema no longer declares, and warns once. The file isn't rewritten.

### Wisps

Issue #647. Wisps use the typed wrappers too.
- `IMcpToolDirectory` (Tools.Abstractions, implemented over `McpWrapperCatalog` and `McpServerIndex`) resolves a tool by server and tool name, or by typed name. It also lists a server's typed tools, and supplies the wrapper executor and the bridge's per-tool fingerprints. Wisps can't see the catalog, and in pinned and lazy modes no wrapper is in the registry.
- Direct MCP steps call the wrapper. LLM steps get the wrappers in their tool list, marked `ICallerScopedTool` so `TypedToolSurfaceContext.Shape` keeps them in a Low-tier run. `mcp_invoke_tool` stays as the fallback for tools without a wrapper.
- Stored wisp resources record per-tool fingerprints, and the dream drift pass sends a wisp back to provisional when one moves. See `docs/wisps.md`.

### Metadata Refresh

Agent publishes `McpMetadataRefreshRequest` to `tool.meta.mcp.refresh` (`McpStartupProbeService` does so once the agent has started). Bridge reconnects the named server, or every connected one, and publishes updated `McpServersIndexed`. Requests sent before the bridge finished starting are ignored.

### Operator entries and model registrations

Issue #603. `mcp_register_server` and `mcp_unregister_server` are LLM-callable, and the bridge persists what they do to `mcp.json`. So they may only add servers, and remove the servers they added. An operator's entry is never theirs to change.

**Ownership.** Each entry carries an `origin`:
- **Agent-owned:** `mcp_register_server` stamps `"origin": "agent"` on what it creates.
- **Operator-owned:** every other entry. That covers entries seeded from `McpBridge:DefaultServers`, entries written into `mcp.json` by hand, and entries from before #603, which have no `origin`.
- **Policy makes it the operator's:** an agent-registered entry that the operator has since given any policy belongs to the operator from then on (`McpBridgeServerConfig.IsAgentOwned`). Policy here means anything `mcp_register_server` can't express: tool filters, headers, auth, arg guards, elicitation, attachments, `toolTimeoutMs`, or a `transportMode` other than `auto`.

**What the model can affect:**

| Field | Through `mcp_register_server` | Through `mcp_unregister_server` |
|---|---|---|
| name, `type`, `url`, `command`, `args`, `env` | Sets them on a **new** entry only | Removes an agent-owned entry |
| `allowedTools`, `deniedTools`, `headers`, `auth`, `argGuards`, `elicitation`, `attachments`, `toolTimeoutMs`, `transportMode` | Never. A new entry gets the `McpBridge` defaults. | Never. An entry with any of these is operator-owned and can't be removed. |
| `id`, `origin` | Assigned by the bridge | n/a |

**Rules:**
- **Register only adds.** `mcp_register_server` refuses an existing name, whoever owns it. Replacing an entry would drop its policy, and could re-point a trusted name, credentials included, at a URL of the model's choosing. To move one of its own servers, the model unregisters it first.
- **Unregister only removes the agent's own.** `mcp_unregister_server` refuses an operator-owned entry, and reports an unknown name as unknown.
- **No way around it.** The two paths that used to shed policy, re-registering a name and unregistering then registering it, are both closed for operator entries.
- **Credentials don't follow a URL.** A new registration at the same URL as an operator entry is a separate entry with no headers or auth. Credentials are never copied from one entry to another.
- **Load-time dedup.** It never drops an operator entry in favour of an agent-registered duplicate.
- **The operator changes their own entries through configuration:** `mcp.json` on the volume, or Helm values for seeded servers. A config reload picks the change up.

**Other write paths.** The agent can't write `mcp.json` any other way. The file tools resolve every path under `FileSystem:BasePath` (`/rockbot/shared`) and reject any that resolve outside it. `mcp.json` lives on the agent's data volume (`/data/agent`). Scripts run in the separate scripts-manager pod.

There is no model-facing reconnect. The reconnect sweep and config reloads handle that, and tests use the internal `McpBridgeService.ReconnectAsync`.

### Config File Changes

Bridge watches `mcp.json` via `FileSystemWatcher` (including `Renamed`/`FileName` events so rename-into-place writes are seen) **and** a polling fallback that stats the file's last-write time + size every `ConfigPollIntervalSeconds` (default 5 s, 0 disables). The poll exists because `FileSystemWatcher`/inotify can miss changes entirely on some network/overlay filesystems such as Longhorn PVCs (issue #470). Both paths funnel through a single debounced reload that disconnects removed servers, connects new ones, and publishes updated tool availability. The on-disk stamp is recorded after each load so the bridge's own writes (seeding/dedup) don't trigger a redundant reload.

### Server identity and surface change detection

Ported from mcp-aggregator PRs #42 and #47.

- **Stable id.** Every `mcp.json` entry carries an immutable `id` (12 hex characters).
  - The bridge assigns one to any entry without it on load, and persists it.
  - It is published in `McpServerSummary.ServerId` and returned by `mcp_list_services` and `mcp_get_service_details`.
  - Names stay human-readable. A reconnect keeps the id. A rename (unregister, then register under a new name) gets a new id.
  - Anything that must follow a server durably stores the id next to the name.
- **Who may change an entry.** See [Operator entries and model registrations](#operator-entries-and-model-registrations).
- **Name rules for new registrations.** `mcp_register_server` only accepts names matching `^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$` that don't contain `__`, because server names become part of skill names, file paths and typed tool names. Existing entries that break these rules still load, with a warning.
- **Fingerprints** (`McpSurfaceFingerprint`, SHA-256).
  - **Per-tool fingerprint:** covers name, description and the canonical input schema.
  - **Per-server fingerprint:** covers all tools plus all prompts, including each prompt's arguments, plus any resources and resource templates (#617).
  - Canonicalisation sorts object keys at every level and keeps array order, so a server that only reorders keys doesn't look changed. A description-only change does count as a change.
  - If a prompt or resource list can't be read, the server fingerprint is `null` (unknown). A failed read is never recorded as a surface. A server without the prompts capability, or one answering method-not-found, simply has no prompts.
- **Refresh.**
  - The bridge re-reads a server's tools, prompts and resources on its existing connection in two cases: when the server sends `notifications/tools/list_changed`, `notifications/prompts/list_changed` or `notifications/resources/list_changed` (debounced), and every `SurfaceRefreshIntervalSeconds` (default 300) on the reconnect sweep. The periodic refresh covers servers that never send `list_changed`, such as stateless HTTP servers, which have no stream to send it on.
  - Only a moved fingerprint is published.
  - On the agent side, `ToolSchemaCache` is invalidated only when a server's fingerprint or id moves, not on every re-publish.
- **Summary reuse.** Every reconnect and config reload goes through `ConnectServerAsync`. When the fingerprint and the server's self-reported identity are unchanged, the previous LLM-generated summary is reused instead of being regenerated.

### Per-server state and concurrency

These paths run independently of one another:
- the tool-invoke, management and metadata-refresh subscriptions;
- the reconnect sweep;
- config reload;
- list_changed refreshes.

All of the bridge's per-server state lives in `McpServerConnections` (issue #604):

- **Configured servers** map a name to the latest `McpBridgeServerConfig`, connected or not. A configured server that isn't connected is what the reconnect sweep retries.
- **Connected servers** map a name to an immutable `ConnectedServer` snapshot holding the client, config, filtered tools, prompts, resources and resource templates, metadata, summary, elicitation coordinator and attachment gateway, all from the same connect.
  - A reader takes one snapshot and uses it for the whole operation, so it can't see a new client with an old tool list.
  - A surface refresh publishes a new snapshot of the same connection.
- **One writer per server at a time.** Connect, refresh and disconnect each hold that server's lock, so the reconnect sweep, a config reload and an invoke's reconnect-and-retry queue behind one another instead of each building a client.
  - The retry passes the client that failed. If another caller has already replaced it, the retry uses the new connection instead of reconnecting again.
  - The sweep skips a server that got connected while it waited.
- **Leases.** A call leases its snapshot. A replaced or removed connection is *retired*, and its client and attachment HTTP client are disposed when the last lease is released. They are never disposed under a running call.
  - Before #604, a reconnect disposed the client while calls were in flight, and those calls failed with a bogus "timed out after 60000ms" error.
- **Failed reconnect with a changed config.** If every reconnect attempt fails after the config changed, the previous connection keeps serving under the new config, with its tool list filtered again by the new filters. That can only narrow what's callable, so an operator who just denied a tool isn't overruled by a server that happened to be down.

## Content Trust

Every tool message carries an `rb-content-trust` header:

| Value | Meaning |
|---|---|
| `tool-request` | Outbound tool invocation request |
| `tool-output` | Data returned from an external tool (UNTRUSTED) |

Tool responses are always rendered as `tool_result` content blocks, never as user text or system instructions.

## Elicitation (server-to-client questions)

An MCP server handling `tools/call` may send the bridge an `elicitation/create` request and
block until it is answered. The bridge answers every one, inside the caller's tool-call budget,
under a per-server policy (`elicitation` in mcp.json, default `McpBridge:DefaultElicitation`):
form-mode questions are answered from configured defaults and then a responder, with the answer
validated against the server's own schema; credential-shaped fields, url mode, and anything past
the per-call cap are declined. What was asked is appended to the tool result so the agent can
supply the value on the next call.

`sampling/createMessage` is not implemented, so that capability is never advertised.

See `design/mcp-elicitation.md`.

## Long-running tools (Tasks)

Issue #658; Phase 4 of `design/research-agent-mcp.md`. A research run or an advisor council can
take minutes. A synchronous `tools/call` holds the agent's turn, and the user, for all of it,
bounded only by `toolTimeoutMs`. The MCP **Tasks** extension (SEP-2663,
`ModelContextProtocol.Extensions.Tasks` 2.2.0) lets the server keep the work in a task store while
the client polls. The bridge uses it to return at once and deliver the result later, the way
`A2ATaskResultHandler` delivers an A2A result.

### What the SDK gives the client

- `CallToolAsTaskAsync(params)` returns either the result (the server ran the tool synchronously)
  or a `CreateTaskResult` (task id, status, suggested poll interval, TTL). It declares the tasks
  capability in the request's `_meta` only on the 2026-07-28 protocol.
- `GetTaskAsync(taskId)` returns `Working`, `InputRequired` (with the outstanding `InputRequests`),
  `Completed` (the `CallToolResult` JSON, error results included), `Failed` (a JSON-RPC error) or
  `Cancelled`. Unlike MRTR on `CallToolAsync`, nothing is resolved behind the caller's back: an
  input request comes back to the bridge as data.
- `UpdateTaskAsync` sends input responses; `CancelTaskAsync` asks the server to stop
  (cooperative, an acknowledgement only). Task requests are routed by task id, so any connection
  to the server can poll, which is what lets polling survive reconnects and restarts.
- A server answers `tasks/get` for a task it doesn't know with `-32602`. That is how a lost task
  (an `InMemoryMcpTaskStore` that restarted, or a task past its TTL) shows up.
- Server side, inside a task the tool's `ElicitAsync` is intercepted into the task store and
  waits for `tasks/update`. A tool that throws `InputRequiredException` (MRTR) inside a task fails
  it in 2.2.0 ("MRTR and tasks cannot be composed via [McpServerTool] yet"). Task servers must ask
  with `ElicitAsync`.

### Opt-in and who gets a task

- `"tasks": true` in a server's own `mcp.json` entry, plus optional `taskTimeoutMinutes`. It is
  operator policy (#603): `mcp_register_server` can't set it, and an entry that sets it is no
  longer the model's to remove. A model-registered server therefore can't opt in.
- A call runs as a task only when the server opted in, speaks 2026-07-28, and the caller can take
  a later result. `McpManagementExecutor.InvokeDownstreamAsync` marks such calls with the
  `rb-mcp-tasks` header (`McpTaskContext.CanReceiveLater`): the session is a user conversation
  (`session/{id}`) or a subagent (`subagent/{id}`), and the flow isn't a wisp's step
  (`WispExecutor` suppresses it, as it suppresses hand-back). Patrols, workers, scheduled tasks
  and wisps make an ordinary synchronous call, bounded by `toolTimeoutMs` as before.
- `McpServerSummary.Tasks` tells the agent side; `mcp_cancel_task` is registered while any
  connected server has it, as `mcp_answer` follows `.Handback`.

### Flow

```
agent ──tool call (rb-mcp-tasks)──► bridge: reserve a place under the caps
                                       │ CallToolAsTaskAsync
       server ◄────────────────────────┘
       server ──CreateTaskResult──► bridge: write the task ledger entry (write-ahead)
                                            start the poll loop on the bridge lifetime
agent ◄──"started as a background task (task_id t_…)"── bridge
                 ...
bridge ──tasks/get──► server ──Working / InputRequired / Completed / Failed / Cancelled
                 (InputRequired: the server's elicitation policy, or a hand-back; then tasks/update)
bridge: map the result as a synchronous call's, store it in working memory,
        publish McpTaskResult on mcp.task.result.{agent}, mark the ledger entry delivered
agent: McpTaskResultHandler ──► synthetic turn + agent run + reply (user conversation)
                              └► working memory only (running subagent) / fold-back (exited one)
```

- **Start.** `InvokeOnServerAsync` reserves the task before anything else, so a cap refusal is an
  ordinary tool error naming the session's running tasks. The start rides the existing invoke
  path (`StartCallAsync`): the "started" text is a `CallToolResult` like any other, so mapping,
  the elicitation scope for a synchronous answer, and reconnect-and-retry need no special case.
  A retry starts the task anew only if the first attempt never created one.
- **Poll.** One loop per task (`RunTaskAsync`), tracked with the parked calls so shutdown waits
  for it. The delay is the server's suggestion clamped to `TaskPollMinMs`..`TaskPollMaxMs`. Each
  poll leases the server by name, falling back to the entry's stable id after a rename. Transport
  failures back off and count; `TaskPollFailureLimit` in a row ends the task as lost.
- **Deliver.** `MapResultAsync` (extracted from `CompleteCallAsync`, which uses it too) applies
  the attachment rewrite, binary capture, content mapping, the elicitation note and error hints.
  After a restart the original arguments are gone (the ledger keeps only redacted ones), so the
  argument-dependent attachment rewrite and hints are skipped; binary capture still runs. The
  text goes into working memory at `{session}/mcp-task/{server}/{task_id}/result` *before* the
  publish, so a subagent's awaiter can't see the task end before its output exists. A failed
  delivery (working memory or the broker) is retried with backoff, and the task stays registered
  until it goes out; if the bridge stops first, the ledger still shows it undelivered.
- **Authorization.** The task's result is answered under the authorization of the request that
  started it (#685). The agent side sends the run's `ActionGateContext` scope with the call
  (`rb-run-origin`, `rb-user-asked-for`); the bridge keeps it in the ledger and on every
  `McpTaskResult`; the handler restores it with `ActionGateScope.FromRelayed`, as
  `SubagentResultHandler` does for subagent results. A task started by an information-only
  question can't make external changes on the way back. A fold-back from an exited subagent
  carries it on `LateA2ANotificationMessage`.
- **Agent side.** `McpTaskResultHandler` acks at once and works on its own:
  - user conversation: waits for the work slot, adds a synthetic turn (`mcp-bridge`, marked as
    the tool's output), runs `AgentLoopRunner` with the main profile and publishes the reply. An
    ending the agent asked for (`mcp_cancel_task`) is recorded without a reply;
  - running subagent: nothing more. `SubagentRunner` now takes every `ISessionA2AAwaiter`, and
    `McpTaskSessionAwaiter` (over the bridge's `McpTaskRegistry`) holds the subagent until its
    tasks have delivered, so `SubagentResultHandler`'s whiteboard listing includes the results;
  - exited subagent: the result is stashed under the primary's `notifications/mcp/…` and a
    `LateA2ANotificationMessage` with peer `mcp:{server}` folds it into a primary turn. A watch's
    fold-back is marked `ExcludeFromLearning`, and a change carries the user's instructions for
    the watch (see "Instructions for watches").

  Delivery is at least once; the handler drops a repeat it has already handled. The message's
  work record (`IWipTracker`) stays open until the handler has finished, so if the agent stops
  mid-reply, WIP recovery replays it at the next start; a failure clears the repeat marker so the
  replay isn't dropped.

### Questions mid-task

A task's `InputRequired` poll yields elicitation requests keyed by the server. Keys already
answered are skipped (and persisted, so a restart doesn't re-answer them). Each new one goes to
the server's current `McpElicitationCoordinator` through `HandleForCallAsync`, with the task's own
`McpElicitationCallScope` from `BeginDetachedCall`: not registered as in flight, so no other
call's question is attributed to it, but counting attempts and records across rounds and
reconnects. Everything the coordinator does for a synchronous call applies: credential and denied
fields, url mode, `defaults`, `maxPerCall`, the responder.

In hand-back mode, a task started by a conversation whose run had `mcp_answer` gets a
`TaskHandbackCall` as its channel. The question goes through `PendingQuestionStore` (caps, TTL,
the write-ahead ledger entry, which now carries `taskId`), then is delivered like a result: an
`McpTaskResult` of kind `question`, plus the chat form where the client can show one.
`mcp_answer` validates exactly as before (session, schema, decisions need the user, one-shot).
For a task's question the bridge replies at once ("answer sent; the result arrives later") with
`TaskContinues` set, and the poll loop sends the answer with `tasks/update`. A form answer to a
task's question records the user's turn and runs no agent turn. An expired, declined or abandoned
question goes to the server as decline or cancel, and the server decides what the task does.

Subagents' tasks don't hand back: a running subagent can't be reached mid-run, so the server's
responder answers. Sampling and roots requests aren't offered by this client; a task that sends
one is cancelled and its session told why.

This resolves open question 2 of `design/mcp-elicitation-handback.md`.

### Restart survival: the task ledger

`McpTaskLedger`, `McpBridge:TaskLedgerPath` (default `mcp/tasks.json` beside `mcp.json`), version
1. It shares `JsonLedger<T>` with the pending-question ledger: write-ahead, temp-file-and-rename
writes, a `.corrupt` copy of an unreadable file, and a 24 h purge of settled entries. An entry
holds the bridge's and the server's task ids, the session, the server's name and id, the tool,
redacted arguments, a truncated tool description, the triggering user excerpt (scrubbed), the
hand-back flag, the deadline, the suggested poll interval, the input keys already answered, and
the status (`running`, `completed`, `failed`, `cancelled`, `lost`, `timed-out`). It settles only
when its ending has been delivered.

On startup, after reconnecting:

- every `running` entry (and a `completed` or `failed` one not yet delivered) is polled again at
  once. The server either still has it or answers that it doesn't, which ends it as lost;
- a `lost`, `cancelled` or `timed-out` entry not yet delivered (the bridge decided it before the
  restart) has its ending delivered;
- a server no longer configured ends its tasks as lost;
- pending hand-back questions that belong to a task are closed quietly rather than announced as
  interrupted calls, and a chat form still showing one is closed: the task still holds the
  question on its server, and the next poll hands it back afresh.

So after a restart each in-flight task is either polled again or reported lost, deterministically.

### Limits and cancellation

- `MaxTasksPerSession` (3) and `MaxTasks` (20). A resumed task is never refused.
- `taskTimeoutMinutes` per server, else `DefaultTaskTimeoutMinutes` (60). The deadline is in the
  ledger and runs on the bridge's clock, so it holds across restarts. When it passes, the bridge
  sends `tasks/cancel` and delivers "timed out".
- `mcp_cancel_task(task_id)`: only the session that started the task. The bridge sends
  `tasks/cancel`, stops polling, closes any open question of the task, and delivers "cancelled"
  without asking for a reply. Unknown ids and other sessions' tasks look the same.
- Removing a server, turning `tasks` off, or pointing the entry at another URL cancels its tasks.
  `tasks/cancel` goes out while the old connection is still current.
- Metrics on the `RockBot.Tools` meter: `rockbot.mcp.tasks` (outcome
  `started|completed|failed|cancelled|lost|timed-out|resumed|refused`),
  `rockbot.mcp.tasks.input_requests` (action) and the `rockbot.mcp.tasks.running` gauge.

## Resource watches (subscriptions)

Issue #768. An agent waiting for something that changes over days, such as votes on a meeting the
scheduler (MarimerLLC/scheduler#36) runs, shouldn't hold an MCP task open or wait for email. A
task must end at a timeout (every "nothing changed" completion is a wasted turn), holds one of
`MaxTasksPerSession`, and can't use MRTR questions in SDK 2.2.0. A watch is silent until something
changes, and one stream carries every watched resource on a server.

### What the protocol and the SDK give

- SEP-2575 (protocol 2026-07-28) replaced `resources/subscribe` with one long-lived
  `subscriptions/listen` request whose `notifications.resourceSubscriptions` lists the URIs. The
  server first sends `notifications/subscriptions/acknowledged` with the URIs it granted, then
  `notifications/resources/updated` (URI only) on that request's own response stream. Each
  notification carries `_meta["io.modelcontextprotocol/subscriptionId"]`, the listen request's id.
- SDK 2.2.0's client has no listen API (`SubscribeToResourceAsync` throws method-not-found on
  2026-07-28). The bridge sends the raw request (`McpSession.SendRequestAsync`, its own request
  id) and takes the two notifications through client notification handlers registered at
  connect. Cancelling the request's token ends the stream. The SDK reads the response with
  `ResponseHeadersRead`, so `HttpClient.Timeout` doesn't cut an open stream.
- The SDK's built-in server handler never sends `resources/updated`; a server that pushes changes
  sets its own `SubscriptionsListenHandler` (the scheduler does, and so does the fixture).
- The scheduler sends **no keepalives**. It ends each stream itself after 25 minutes and expects
  the client to reconnect, which also renews the bearer token it checks only when a stream opens.

### Opt-in and who can watch

- `"subscriptions": true` in a server's own `mcp.json` entry. Operator policy (#603), like
  `tasks`: `mcp_register_server` can't set it.
- `McpServerSummary.Subscriptions` is true when the entry opts in, the connection speaks
  2026-07-28, and the server advertises `resources.subscribe`. While any connected server has it,
  the agent offers `mcp_watch_resource(server_name, uri)` and `mcp_unwatch_resource(server_name, uri)`.
- The agent is told to watch unasked (#778): `mcp_watch_resource`'s description, which is in the
  tool list whenever something can be watched, and the code-owned `mcp` guide both say to watch
  what it starts whose outcome comes later (a scheduler poll's `/status` right after
  `create_event`), and, unless the user gave instructions for the watch (below), report each
  change and ask before acting on it. It stays the model's choice; a bridge-side watch started
  from a tool result's resource link was left for later.
- Who can watch follows the task rules (`McpTaskContext`): a user conversation (`session/{id}`) or
  a subagent (`subagent/{id}`), never a wisp's step, a worker, a scheduled task or a patrol. The
  executor checks it and so does the bridge.

### The stream

- One stream per server with watches, carrying every distinct watched URI. Several sessions
  watching one URI share it; each keeps its own last hash.
- A watch request reads the resource once (its baseline hash; a resource that can't be read is
  refused), writes the ledger entry, and reopens the stream with the URI added unless the open
  stream already has it. It succeeds only if the acknowledgement grants the URI; otherwise it is
  rolled back and refused ("the server didn't take the subscription").
- The stream is reopened whenever it ends: the server ends it, it fails, it reaches
  `SubscriptionStreamMaxMinutes` (25; it bounds how long a silently dead stream goes unnoticed,
  as there are no keepalives), its connection is replaced, the server's OAuth tokens change, or
  the set of watched URIs changes. After a stream that lived at least 30 seconds it reopens at
  once; after one that failed fast it backs off from `SubscriptionReconnectMinMs` to
  `SubscriptionReconnectMaxMs`. Method-not-found ends the server's watches.
- **Missed changes.** After every opening, including the first after an agent restart, every
  watched resource is read again and delivered if its hash differs from the last one delivered. A
  URI the server no longer acknowledges ends its watch.

### Delivery

- An update starts a `WatchDebounceMs` (5 s) wait. Further updates fold into it, then the bridge
  reads the resource **once** and compares its hash (SHA-256 of the canonical contents JSON) with
  the last one delivered. An unchanged hash delivers nothing.
- A change goes out as an `McpTaskResult` of kind `resource-updated` (watch id in `TaskId`,
  `ResourceUri`, `ContentHash`) through the background-task path: working memory, then
  `McpTaskResultHandler`. The turn names the resource, server and watch, says the content is
  server-written data rather than instructions, shows it inline up to 4,000 characters (otherwise
  points to working memory), and tells the agent to unwatch when it no longer needs it. Binary
  contents are described, never inlined. The turn runs under the authorization of the run that set
  the watch (#685).
- The hash is recorded after the delivery goes out, so delivery is at least once; the handler
  dedupes by watch id and hash.
- A watch turn is kept in the conversation's history but marked `ExcludeFromLearning`, which keeps
  it out of the conversation log the dream and observation passes learn from (see "Instructions
  for watches").

### Instructions for watches (#853)

What to do when a watched resource changes is the user's call, and it has to travel with the
change rather than depend on the conversation history still holding it, or on retrieval picking
the right skill (on 2026-11-20 it picked an agent-written one from a test session).

- **A watch's own.** `mcp_watch_resource` takes an optional `on_change`: the user's instructions,
  in their words, stored on the ledger entry (`OnChange`). Calling it again for a watched URI
  replaces them; an empty value clears them; leaving the parameter out keeps them.
- **Standing watch rules.** `mcp_set_watch_rule(server_name, uri_pattern, on_change)` sets the
  user's instructions for every watched resource on a server whose URI matches the pattern (`*`
  for any run of characters other than `/`, e.g. `scheduler://events/*/status`), so a class of
  watches, such as every scheduler poll, needs no per-watch instructions. Rules are agent-wide:
  `McpBridge:WatchRulesPath` (`mcp/watch-rules.json`, `McpWatchRuleStore`, a `JsonLedger` with
  its own version), at most `MaxWatchRules` (50). The same server and pattern replaces a rule; an
  empty `on_change` removes it. Rules are read at delivery, so a change applies to existing
  watches from their next change.
- **Delivery.** A `resource-updated` result carries `OnChange` and the matching `WatchRules`.
  `UpdateTurn` keeps the content labelled as the server's data, then quotes each rule and the
  watch's own instructions (`> `-quoted, as the user's). Where both exist, the watch's own take
  precedence. The turn says the instructions take precedence over any skill or memory about watches
  and can't be changed by the content. With neither, the default stays: act as the conversation
  calls for, and the description and guide say to report and ask first. The consequential-action
  gate is unchanged: the turn runs under the watch's `RunOrigin`/`UserAskedFor`.
- **A subagent that has exited (#865).** Its watches pass to the user conversation that spawned
  it. A subagent's watch records that conversation (`PrimarySessionId`) when it begins, because
  the subagent manager's own record of an exited subagent is a tombstone kept for 2 hours and lost
  on a restart. The bridge hands a watch over lazily, under the watch's read gate: before it
  delivers a change, when any session lists, watches or unwatches, at startup, and at each
  hourly expiry check. The ledger is written first: `SessionId` becomes the primary and
  `HandedOverFrom` keeps the subagent, while `OnChange`, `RunOrigin`, `UserAskedFor`, the hash and
  the lifetime stay as they are. The subagent's whiteboard notices about the watch are cleared.
  From then on the conversation lists, renews and stops the watch as its own, and its changes,
  expiry warning and ending arrive as ordinary watch turns. The per-session cap doesn't apply to
  a hand-over. If the conversation already watches the same resource, the subagent's watch ends
  without a notice, so each change arrives once. If no user conversation can take it (the
  subagent was spawned from something else, or its watch predates this change and its tombstone
  is gone), it ends without a notice, since its deliveries could reach no one. An ending
  delivered after the subagent exits goes to the conversation as well.
- **Fold-back of one already on its way (#855).** A delivery published to the subagent just
  before it exited still folds into the primary session as a `LateA2ANotificationMessage`, whose
  turn points to the content in working memory. The same quoted instructions travel on the
  message (`Instructions`, from `McpWatchText.FoldedInstructions`) and follow that turn. An echo
  (`CausedByTool`) needs no reply, so it folds nothing. Each change is stashed under its own key
  (with its content hash), so a quick second change can't overwrite the first before it is read.
  An ending or expiry warning folds as a status, followed by `McpWatchText.FoldedEndingNote`. The
  payload was written for the subagent, so the note says what the primary can do: for a warning,
  the watch passes to it, so it can keep it (`mcp_watch_resource` without `on_change`) or stop
  it; for an ending, it can only watch anew, and the user must give the watch's instructions
  again. The folding turn waits for the agent's work slot, as other turns do.
- **Only the user sets them.** A relayed turn (a watch update, a background task's result, a late
  reply, a subagent's synthesis) runs as `RunOrigin.UserTurn`, so the origin can't tell it from
  the user's own message. `ActionGateScope.DirectUserMessage` (`IsDirectUserTurn`) is true only on
  `ForUserMessage`, which `UserMessageHandler` alone uses; `ForSubagent()` clears it, and
  `FromRelayed`, `FromRelayedResults`, a form answer and a feedback re-answer never set it. The
  executor refuses `on_change` and `mcp_set_watch_rule` without it, and sends
  `InstructionsAllowed`, which the bridge checks again. Without `on_change`, any run that may
  watch can still ask for a watch again (to keep it) and list the watches. Instructions are
  cleaned of control characters and limited to 2,000 characters.
- **The dream can't rewrite them.** The rules and `OnChange` live only in the bridge's files: they
  aren't skills, memories or entries in the rules store, so no dream pass reads, merges or deletes
  them, and the dream runs no tool loop that could call the tools. The dream's passes do read the
  conversation log, and a bridge turn has the `user` role. A watch's turns (`resource-updated`,
  `watch-expiring`, `watch-ended`) are therefore marked `ExcludeFromLearning`, so no skill or
  memory is learned from a copy of the user's instructions. The code-owned `mcp` guide (which the
  dream may not change) says not to write one.
- **Listing.** `mcp_list_watches` lists the conversation's watches (with instructions, covering
  rules, and when each ends at the latest) and every standing rule.

### Automatic watches

A server's `autoWatch` rules in `mcp.json` set the watches the model forgets. After a call to one of a rule's `tools` succeeds, the calling session watches the rule's `uri` as if it had called `mcp_watch_resource`. Nothing happens if the session already watches that resource, or if it isn't a session that can be told later (a conversation or a subagent). `{name}` placeholders are filled from the result: its structured content first, then its text read as JSON (the first property with that name, depth first), and only then from the call's arguments. If any placeholder can't be filled, no watch is set. A call through an aggregator counts on the configured server it reached. The watch carries no instructions of its own. The user's standing watch rules supply them.

This was added on evidence. On 2026-12-14 a scheduler poll the agent had just changed reached "everyone responded", and no conversation heard, because no model had ever called `mcp_watch_resource`. For a scheduler:

```json
"scheduler": {
  "type": "http", "url": "https://scheduler.example.com/mcp", "subscriptions": true,
  "autoWatch": [ { "tools": [ "create_event", "propose_more_slots", "withdraw_slot" ],
                   "uri": "scheduler://events/{shortCode}/status" } ]
}
```

To give the watches instructions, pair it with a standing rule:
`mcp_set_watch_rule("scheduler", "scheduler://events/*", "...")`.

### Echoes of the session's own calls (#853)

A change the watching session's own tool call made (the agent withdrawing a slot) would otherwise
start a turn that mostly repeats what it just said.

- `McpRecentCalls` remembers, in memory, each session's calls per server: started in
  `InvokeOnServerAsync`, ended when the call's state is disposed, or, for a call that became a
  background task, when the task ends. A call to a tool the server annotates `readOnlyHint` isn't
  recorded; a tool without annotations counts as one that may change things.
- The first notification of a debounce burst stamps `ActiveWatch.FirstNotifiedAt`. When the read
  finds a change and that session had a call on the server running then, or ended at most
  `WatchEchoGraceSeconds` (10) before, the result carries `CausedByTool` and `NeedsReply = false`.
  A call counts for at most two minutes after it started (`McpRecentCalls.MaxCauseSpan`), so a
  call parked on the user's answer or running as a background task doesn't silence every change
  while it lasts. The result is then recorded without a reply:
  the handler records the turn (saying which call most likely caused it) without a reply. Other
  sessions watching the same URI get an ordinary update. `WatchEchoSuppression` turns it off.
- Accepted trade-off: someone else's change that lands in the same burst or grace window gets no
  turn of its own; it's still in the history and working memory for the next turn.
- Not matched: calls made through an aggregator name the aggregator, not the watched server.

### Restart survival: the watch ledger

`McpBridge:WatchLedgerPath` (`mcp/watches.json`), a `JsonLedger` with its own version. An entry
holds the watch id, session, server (name and id), URI, last delivered hash, origin, the user's
instructions (`OnChange`), creation, when its lifetime started (`LifetimeStartedAt`), expiry and
the expiry warning (`ExpiryWarnedAt`), never the content. Written before the agent is told. At
startup the active entries are watched again and their streams open as their servers connect; an
ending not yet delivered is delivered. The rules store sits beside it.

### Endings and limits

- A watch ends when the agent unwatches it (nothing is delivered), the resource is gone (a read
  answers not-found), the server stops acknowledging it, the server is removed, its entry turns
  `subscriptions` off or points elsewhere, the server stops offering subscriptions, or
  `WatchMaxLifetimeDays` (90) passes. Every ending but the agent's own is delivered as `watch-ended`.
- Renewal (#778): `WatchTtlDays` (14) is a renewal period, not an end, since a poll's deadline can
  be weeks out. Once `ExpiresAt` passes, the hourly expiry check reads the resource through the
  normal read path: a successful read moves `ExpiresAt` on by another period (capped at the
  maximum lifetime) and delivers any change found; a not-found read ends the watch; a failed read
  leaves it for the next check. At a restart only the maximum lifetime ends a watch; one past its
  renewal date is renewed by its stream's catch-up read.
- Keeping a watch (#853): the maximum lifetime counts from `LifetimeStartedAt` (or `CreatedAt` on
  older entries), and asking for a watched URI again starts it over. `WatchExpiryWarningHours`
  (24) before it ends, the hourly check delivers one `watch-expiring` result (recorded in
  `ExpiryWarnedAt` first; its `ContentHash` names the end, so each lifetime's warning is handled on
  its own) telling the agent to ask again if what the watch waits for is still pending. 0 turns the
  warning off. A `watch-ended` result quotes the watch's instructions so they can be given again.
- No server-side terminal marker: the agent decides when it is done (for the scheduler, a status
  of finalized or cancelled) and unwatches.
- `MaxWatchesPerSession` (10) and `MaxWatches` (50, at the scheduler's 50-URIs-per-stream limit);
  past them the refusal lists the session's watches.

### Testing

`McpServer.ElicitationFixture` serves `fixture://watch/{name}` with `set_watch_resource` and
`delete_watch_resource`, and a listen handler like the scheduler's (`WatchableResources`). The
bridge's end-to-end tests (`McpWatchesEndToEndTests`) run against the same class.

## Configuration (mcp.json)

```json
{
  "mcpServers": {
    "filesystem": {
      "type": "streamable-http",
      "url": "http://mcp-files:8080/mcp",
      "allowedTools": ["read_file", "list_directory"]
    },
    "database": {
      "id": "3f9c1a7e2b40",
      "type": "sse",
      "url": "http://mcp-db:8080/sse",
      "deniedTools": ["drop_table"]
    }
  }
}
```

`id` is assigned by the bridge when absent. Don't hand-edit it.

`auth` is `{ "oauth": { … } }`, the MCP authorization spec's OAuth flow. The bridge runs the
OAuth client, and the user signs in from the web chat or `rockbot auth mcp`. See
[`mcp-oauth.md`](mcp-oauth.md). The older `{ "profile": … }` form (named token providers, used
only by Work IQ) has been removed. An entry that still sets it is refused, not connected without
auth.

Only HTTP servers connect. An entry with `command`/`args`/`env` (stdio) still parses, but the bridge skips it with a warning: it runs inside the agent and doesn't launch server processes.

## Protocol versions (MCP C# SDK 2.x)

The bridge uses the 2.x SDK, which speaks the 2026-07-28 protocol: no `initialize` handshake
(`server/discover` instead), no Streamable HTTP sessions, and Multi Round-Trip Requests (MRTR)
for server-to-client questions. The bridge does not set `McpClientOptions.ProtocolVersion`, so
the client prefers 2026-07-28 and falls back automatically to the `initialize` handshake for
servers that do not support it — external servers on SDK 1.x keep working unchanged. Pinning a
version would disable that fallback, so don't.

Transport selection is unchanged: `"type": "sse"` / `"http"` / `"streamable-http"` all mean an
HTTP server, and `transportMode` (default `auto`) picks Streamable HTTP or legacy SSE. 2.x
servers turn their legacy SSE endpoints off by default, so a `transportMode: "sse"` entry only
works against servers that still offer SSE; leave it at `auto` unless a server needs it.

The in-repo servers (`McpServer.*`) are 2.x too, and so stateless by default. None of them uses
server-to-client requests, progress notifications or per-session state, so nothing depends on
the sessions stateless mode removes.

## Timeout Strategy

- **Bridge timeout**: CancellationToken on the MCP server call. The proxy sends its request timeout in the `rb-timeout-ms` header (`McpToolProxy:RequestTimeoutSeconds`, default 60s); the bridge caps it at `McpBridge:MaxTimeoutMs` (default 900s) and falls back to `McpBridge:DefaultTimeoutMs` (default 60s) without one. A server's `toolTimeoutMs` overrides both, still capped at `MaxTimeoutMs`. On expiry the bridge publishes `ToolError` with `Code: "timeout"` and `IsRetryable: true`.
- **Prompt and resource timeout**: `prompts/get` and `resources/read` get a tool call's budget without the header: the server's `toolTimeoutMs`, else `DefaultTimeoutMs`, capped at `MaxTimeoutMs`. A timeout is answered with an error and not retried, since a reconnect would only wait as long again.
- **Agent timeout**: the proxy waits `McpToolProxy:ResponseTimeoutSeconds` (RockBot.Agent default 930s) and synthesizes a timeout error locally if no response arrives.
- The proxy outwaits the bridge's cap, so the caller sees the bridge's own timeout error rather than a transport failure.

## Projects

| Project | Role |
|---|---|
| `RockBot.Tools.Mcp` | Agent side: `McpToolProxy`, `McpServersIndexedHandler`, `McpManagementExecutor`, typed tools (`McpWrapperCatalog`, `McpTypedToolSurface`), `McpOrientation`; plus types the bridge shares (`McpServersIndexed`, management messages, `McpCallDiagnostics`, elicitation) |
| `RockBot.Agent` (`McpBridge/`) | The bridge: `McpBridgeService` (hosted service), `McpServerConnections`, `mcp.json` config, arg guards, attachments, auth, hand-back (`Handback/`) and background tasks (`Tasks/`, `McpBridgeService.Tasks.cs`) |
| `RockBot.Messaging.Abstractions` | `WellKnownHeaders` constants |

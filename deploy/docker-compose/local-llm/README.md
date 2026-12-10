# RockBot (vanilla) on qwen4 via Tailscale

A stock RockBot pointed at `qwen4-35b-a3b-basalt`, served on another machine on
your tailnet and reached at `https://<llm-host>.<your-tailnet>.ts.net/v1`. The real
address lives only in `.env` (gitignored).

Compose project name is **`rockbot-local`**, deliberately distinct from the
`rockbot` project in the parent directory — that one is the heavily-customised
Grok storytelling agent. Nothing here touches it: separate project, separate
volumes, separate ports, separate `agent-data`. Both can run at once.

## What "vanilla" means here

`agent-data/` starts empty, so the init container seeds the **stock** profile
(`directives.md`, `soul.md`, `memory-rules.md`, `style.md`, dream prompts …)
straight from the image. No prompt has been edited. All LLM wiring lives in
`.env` (gitignored, never committed); `agent.extra.env` is the optional place
for raw .NET config overrides the compose file has no dedicated variable for.

To get back to a virgin agent: `docker compose ... down`, then drop the data
volume (`docker volume rm rockbot-local_agent-data`). If `AGENT_DATA_PATH` is
set to a host directory instead, `rm -rf` that directory.

## The endpoint

| Setting | Value |
|---|---|
| Endpoint | `https://<llm-host>.<your-tailnet>.ts.net/v1` (OpenAI-compatible) |
| API key | any non-empty value — `dummy` in `.env` |
| Model | `qwen4-35b-a3b-basalt` (all three tiers) |
| Context | 128K (`n_ctx: 131072`) |

The server accepts any non-empty `Authorization` bearer; the agent's OpenAI
client insists on one, hence the dummy. To point the stack at a different
model or machine, edit `LLM_ENDPOINT` / `LLM_MODEL_ID` / `LLM_API_KEY` in
`.env` and `docker compose restart agent`.

## Ports

| Service | Host port | Why |
|---|---|---|
| Blazor UI | **8090** | 8080 belongs to the parent `rockbot` stack |
| RabbitMQ AMQP | **5673** | 5672 belongs to the parent `rockbot` stack |
| RabbitMQ management | **15673** | 15672 belongs to the parent `rockbot` stack |

## Run

Prerequisites: **the LLM host is up and serving the model**, and Tailscale is
running on this host (container traffic egresses through the host's tailnet
interface). Quick check from either side:

```bash
curl -s https://<llm-host>.<your-tailnet>.ts.net/v1/models   # expect the model id
```

No Tailscale sidecar, `extra_hosts`, or firewall rule is needed — Docker
Desktop's DNS forwarding and NAT handle `*.ts.net` names and 100.64/10
destinations out of the box (verified from inside a container).

```bash
cd /s/src/rdl/rockbot
docker compose -f deploy/docker-compose/local-llm/docker-compose.yml \
  --env-file deploy/docker-compose/local-llm/.env up -d --build
```

UI: <http://localhost:8090>

CLI against this stack (note the non-default port):

```bash
RabbitMq__HostName=localhost RabbitMq__Port=5673 \
RabbitMq__UserName=rockbot RabbitMq__Password=rockbot \
  dotnet run --project src/RockBot.UserProxy.Cli -- chat
```

One-shot from the host shell:

```bash
RabbitMq__HostName=localhost RabbitMq__Port=5673 \
RabbitMq__UserName=rockbot RabbitMq__Password=rockbot \
  dotnet run --project src/RockBot.UserProxy.Cli -- chat --message "hello" --output text
```

## Verified working (2026-12-09)

Probed against the live server before and after bringing the stack up:

- **Container → tailnet networking** — DNS resolution of the MagicDNS name,
  TLS to the Tailscale Serve certificate, and egress to the 100.x destination
  all work from inside a container with no extra configuration.
- **Native tool calling** — real `tool_calls` with valid JSON arguments,
  `finish_reason: "tool_calls"`. No text-based tool-call fallback needed.
- **Reasoning isolation** — thinking comes back in `reasoning_content`, so no
  `<think>` blocks leak into replies.
- **End-to-end turn** — a one-shot CLI message dispatched `save_memory` with
  correct category/tags, ran its briefing-queue searches, and produced a
  correct final reply; the memory persisted to the volume.
- **Speed** — ~1086 tok/s prompt processing, ~333 tok/s generation (with
  speculative decoding). A full turn completes in seconds.
- **All three tiers** resolve to `qwen4-35b-a3b-basalt`.

## Watch items

- **No prompt caching observed** — the server reports `cache_n: 0`, unlike the
  old llama.cpp setup which reused the KV prefix across tool-loop iterations.
  At the speeds above it doesn't matter, but multi-iteration turns re-process
  the full prompt each time.
- **`LlmCallTimeout` defaults to 90s** per attempt. Fine for this model's
  speed; if a heavy turn ever times out, raise it via `agent.extra.env`
  (`AgentHost__LlmCallTimeout=00:04:00`). The HTTP `NetworkTimeout` is pinned
  at 5 minutes in `Program.cs`.
- **The stack is only as available as the LLM host + Tailscale.** If the agent
  starts failing LLM calls, check that machine is up and serving before
  debugging RockBot.
- **Model behaviours**: no `model-behaviors/qwen4/` directory exists, so the
  model runs on framework defaults. If a qwen4-specific prompt tweak is ever
  needed (e.g. a date-restatement rule), add
  `agent-data/model-behaviors/qwen4/additional-system-prompt.md` and
  `docker compose restart agent` — behaviour files are resolved once per
  client lifetime, unlike the profile `.md` files which hot-reload.

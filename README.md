# Mini-RockBot

An experiment: can an agent be **at least as capable as [RockBot](https://github.com/MarimerLLC/rockbot)**,
keep its principles, and be far smaller, by letting a capable model do the work RockBot's
scaffolding does today?

RockBot's principles, kept here:

- The model never holds a credential. A bridge holds every key and is the only way out to MCP
  servers and A2A agents.
- MCP and A2A are the integration surfaces, in both directions, including callbacks
  (watches, long-running tasks, questions).
- Safety boundaries are code, not prompts: the approval gate, budgets, the sandbox.

What changes: a small kernel (durable inbox, per-session serializer, one model loop), a sandboxed
shell with a workspace of files, and about ten tools. Memory, skills and saved pipelines are
files the model reads and writes.

## Design

The design and its decisions live in the RockBot repository:

- [design/mini-rockbot.md](https://github.com/MarimerLLC/rockbot/blob/main/design/mini-rockbot.md):
  the proposal, architecture, risks, parity checklist and decisions
- [design/mini-rockbot-bridge-audit.md](https://github.com/MarimerLLC/rockbot/blob/main/design/mini-rockbot-bridge-audit.md):
  phase 0, the MCP bridge audit

This repository's own plans are in [docs/](docs/).

## Running it

Mini-RockBot runs as three containers with Docker Compose:

| Container | Holds | Network |
|---|---|---|
| `host` | The agent: kernel, model loop, AG-UI channel. **No credentials**, no Docker access | Reaches the bridge and the sandbox; its port is published on 127.0.0.1 for your clients |
| `sandbox` | The model's shell and the workspace (`/work`). No credentials | Internal only: no route to the internet |
| `bridge` | **Every key**: model provider keys today, MCP server keys and OAuth tokens later | The only container with a route out |

The Host reaches the model provider through the bridge, which adds the key, so a bug in the agent
cannot leak one. Only random tokens, scoped to each pair of containers, cross between them.

```bash
scripts/init-env.sh              # writes .env with fresh tokens (Git Bash on Windows)
# edit .env: set ANTHROPIC_API_KEY, or LOCAL_MODEL_ENDPOINT for an OpenAI-compatible server
docker compose up -d --build
```

Then chat with the CLI (`src/MiniRockBot.Cli`), using `MINIROCKBOT_ACCESS_TOKEN` from `.env`:

```bash
export MINIROCKBOT_TOKEN="<MINIROCKBOT_ACCESS_TOKEN from .env>"
dotnet run --project src/MiniRockBot.Cli -- --thread demo                    # REPL
dotnet run --project src/MiniRockBot.Cli -- --thread demo -p "Hello"         # one message
dotnet run --project src/MiniRockBot.Cli -- listen                           # notifications
```

`--output jsonl` prints the raw AG-UI events, one per line. The workspace and the agent's data
are Docker volumes (`minirockbot_workspace`, `minirockbot_host-data`); set
`MINIROCKBOT_WORKSPACE` in `.env` to a directory to keep the workspace where you can read and
edit it. On Linux that directory must be writable by the containers' user (uid 1654), for
example with `chown 1654 <dir>`.

### Running the Host from an IDE

`compose.debug.yaml` starts only the bridge and the sandbox, on 127.0.0.1:5296 and :5297, which
the Host's `appsettings.json` points at. Give the Host the tokens from `.env` with user-secrets
(`Host:AccessToken`, `Bridge:Token`, `Sandbox:Token`) and run it with `dotnet run`. In this setup
the Host is not contained; use it for debugging.
## Status

Phase 1 (the kernel) is done: see the [scorecard](docs/scorecard.md). Phase 2 (the bridge) is in
progress. Nothing here is ready for use.

## License

MIT. See [LICENSE](LICENSE).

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

## Running locally

Secrets and endpoints go in user-secrets, never in `appsettings.json`:

```bash
cd src/MiniRockBot.Host
dotnet user-secrets set "Host:AccessToken" "<any long random string>"
dotnet user-secrets set "Models:strong:ApiKey" "<Claude API key>"            # native Anthropic
dotnet user-secrets set "Models:local:Endpoint" "<OpenAI-compatible base URL>" # e.g. a local model server
dotnet run --launch-profile http                                             # listens on 127.0.0.1:5295
```

Then chat with the CLI (`src/MiniRockBot.Cli`):

```bash
export MINIROCKBOT_TOKEN="<the access token>"
dotnet run --project src/MiniRockBot.Cli -- --thread demo --model local      # REPL
dotnet run --project src/MiniRockBot.Cli -- --thread demo -p "Hello"         # one message
```

`--output jsonl` prints the raw AG-UI events, one per line.

## Status

Phase 1 (the kernel) is in progress. Nothing here is ready for use.

## License

MIT. See [LICENSE](LICENSE).

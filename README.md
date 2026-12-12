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

## Status

Phase 1 (the kernel) is in progress. Nothing here is ready for use.

## License

MIT. See [LICENSE](LICENSE).

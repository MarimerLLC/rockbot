# CLAUDE.md

Guidance for Claude Code when working in this repository.

## What this is

RockBot v2 (formerly Mini-RockBot): an agent at least as capable as RockBot v1,
with the same principles, built as a small kernel plus a credential-holding bridge plus a
sandboxed shell. The design, decisions and parity checklist are in `docs/design/mini-rockbot.md`;
read it before changing architecture. Plans are in `docs/`.

RockBot v1 lives on the `rockbot-v1` branch (tag `v1-final`). Its NuGet packages (`release/v0.21.x`
branches cut from it) come from there, and its docs stay in that branch's `docs/`; changes to v1
are PRs into `rockbot-v1`. The rockbot.dev site (GitHub Pages, Jekyll with the just-the-docs
theme) is built from `docs/` on `main`.

## Build and test

```bash
dotnet build RockBot.slnx
dotnet test RockBot.slnx
bash scripts/loc.sh   # size budget report
docker compose up -d --build   # run it (see README; .env from scripts/init-env.sh)
dotnet run --project tools/RockBot.Scenarios -- -m strong   # parity scenarios on real models
```

The scenario runner (`tools/`, outside the size budget: it is a test harness, not the agent)
starts a fresh Compose project per `scenarios/*.json` file, with model keys from `.env` or its
own environment, and writes results under `scenario-results/` (ignored). It calls real models
and costs money on `strong`. The scorecard is `docs/scorecard.md`.

Tests that need Docker return `Assert.Inconclusive` when Docker is unavailable.

## Principles that are code, not prompts

- **Nothing trusts the model.** The model never holds a credential. Model-written code runs only in
  the sandbox container, never in the kernel process.
- **The agent holds no keys.** Every credential (model provider keys, MCP server keys, OAuth
  tokens) lives in the bridge's container and configuration. The Host gets tokens, never keys,
  and has no Docker access. Don't add a key setting to the Host or the sandbox.
- **Things the model must not change live outside the workspace**: budgets, autonomy rules, the
  bridge's server list, the kernel's own prompt.
- **Scaffolding is added only on evidence.** Do not add nudges, argument repair, routing or
  similar compensation for the model unless a parity checklist item failed without it. Note the
  failing item in the commit.
- **Size budget**: about 8,000 lines for the bridge (`src/*Bridge*`) and about 6,000 for
  everything else. `scripts/loc.sh` reports it in CI. MCP servers under `servers/` (such as the
  web server) are separate services the bridge calls like any other, outside the budget; the
  script reports their size on its own line.

## Conventions

- .NET 10, nullable and implicit usings on (set in `Directory.Build.props`).
- MSTest for tests. Async-first; no blocking calls.
- Configuration: the standard .NET stack (`appsettings.json`, environment variables,
  `dotnet user-secrets`, Kubernetes Secrets). No custom config mechanisms.
- Console apps use `Spectre.Console`.
- **This repository is public.** Never commit secrets, API keys, tailnet host names or personal
  data. Endpoints go in user-secrets or environment variables.
- Code ported from RockBot v1 names its source in a header comment:
  `// Ported from MarimerLLC/rockbot <path> at <commit>.` (a commit on `rockbot-v1`).

## Workflow

- Every change is a branch and a pull request; never commit to `main` directly.
- Work in a git worktree under `S:/src/rdl/rockbot-wt/`, never in the main checkout.
- Squash-merge pull requests.

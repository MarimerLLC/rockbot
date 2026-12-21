---
title: Home
layout: home
nav_order: 1
permalink: /
description: "An autonomous, cloud-native personal agent."
---

# RockBot
{: .fs-9 }

An autonomous, cloud-native personal agent.
{: .fs-6 .fw-300 }

[Get started](getting-started.md){: .btn .btn-primary .fs-5 .mb-4 .mb-md-0 .mr-2 }
[Design](design.md){: .btn .fs-5 .mb-4 .mb-md-0 .mr-2 }
[View on GitHub](https://github.com/MarimerLLC/rockbot){: .btn .fs-5 .mb-4 .mb-md-0 }

---

## What is RockBot?

RockBot is a personal AI agent that works for you around the clock: it chats with you, reads
and acts on your email, calendar, files and other services through MCP servers, works with
other agents over A2A, runs scheduled tasks, watches for changes, and asks before it does
anything that matters.

It is built so that a capable model can do real work without being trusted with your secrets:

- **The model never holds a credential.** A bridge holds every key (model providers, MCP
  servers, OAuth tokens) and is the only way out to MCP servers and A2A agents.
- **Model-written code runs only in a sandbox,** a separate container with a workspace of files
  and no network of its own.
- **MCP and A2A are the integration surfaces,** in both directions, including callbacks:
  resource watches, long-running tasks and questions for the user.
- **Safety boundaries are code, not prompts:** the approval gate, budgets and the sandbox.

The agent itself is small: a kernel (durable inbox, a serializer per session, one model loop), a
sandboxed shell, and about ten tools. Memory, skills and saved pipelines are files the model
reads and writes. It runs as a handful of containers with Docker Compose or on Kubernetes, and
works with frontier models (Anthropic) and self-hosted ones (any OpenAI-compatible endpoint).

You can get an overview via this [RockBot web presentation](https://marimerllc.github.io/rockbot-presentation/).

## RockBot v2

This is RockBot v2. It began as Mini-RockBot, an experiment in whether an agent could be **at
least as capable as RockBot v1**, keep its principles, and be far smaller by letting a capable
model do the work v1's scaffolding did. It was developed in
[MarimerLLC/mini-rockbot](https://github.com/MarimerLLC/mini-rockbot) (now archived) and replaced
v1 on `main`.

**RockBot v1**, the event-driven agent framework on a RabbitMQ message bus, lives on the
[`rockbot-v1`](https://github.com/MarimerLLC/rockbot/tree/rockbot-v1) branch (tag `v1-final`).
Its NuGet packages (`RockBot.*`) are released from that branch. The
[RockBot v1 documentation](https://github.com/MarimerLLC/rockbot/tree/rockbot-v1/docs) is on that
branch on GitHub.

## Documentation

- [Getting started](getting-started.md) — run it with Docker Compose
- [Models](models.md) — models, retries and fallbacks; background runs
- [MCP servers](mcp-servers.md) — reaching servers through the bridge: the web, files, OAuth
  sign-in, approvals, operations, questions and watches
- [A2A agents](a2a.md) — talking to other agents over A2A, and other agents asking RockBot
- [Notifications and location](notifications-location.md) — push notifications; following your location
- [Schedules](schedules.md) — scheduled tasks
- [Usage](usage.md) — tokens and estimated cost per run
- [Clients](clients.md) — the web UI and the CLI
- [Deployment](deployment.md) — from an IDE to Kubernetes; telemetry; importing from v1
- [Design](design.md) — the architecture and its principles
- [Status](status.md) — status, roadmap and releases
- [Project history](history.md) — the plans, the scorecard and the design documents

## Community

- [Discord server](https://discord.gg/eQjxWG6KYN)

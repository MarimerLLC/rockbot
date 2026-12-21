---
title: Deployment
nav_order: 10
has_children: true
---

# Deployment

RockBot runs as a handful of containers. [Docker Compose](getting-started.md) is the simplest way;
the pages here cover the rest.

## Running the Host from an IDE

`compose.debug.yaml` starts only the bridge and the sandbox, on 127.0.0.1:5296 and :5297, which
the Host's `appsettings.json` points at:

```bash
docker compose -f compose.yaml -f compose.debug.yaml up -d --build bridge sandbox
```

Give the Host the tokens from `.env` with user-secrets
(`Host:AccessToken`, `Bridge:Token`, `Sandbox:Token`) and run it with `dotnet run`. In this setup
the Host is not contained; use it for debugging.

## The child pages

- [Kubernetes](deployment/kubernetes.md) — the same containers as Deployments, with a NetworkPolicy and a
  tailscale Ingress
- [Telemetry](deployment/telemetry.md) — traces, metrics and logs over OTLP; the Grafana dashboard
- [Importing from RockBot v1](deployment/import-from-v1.md) — a one-time copy of v1's knowledge into the
  workspace

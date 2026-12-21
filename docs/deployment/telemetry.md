---
title: Telemetry
parent: Deployment
nav_order: 2
---

# Telemetry

The Host, the bridge and the web server export traces, metrics and logs over OTLP (gRPC) when
`Telemetry__Enabled` is true. They read it, like the endpoint, from the optional ConfigMap
`rockbot-v2-telemetry`:

```bash
kubectl create configmap rockbot-v2-telemetry -n rockbot \
  --from-literal=Telemetry__Enabled=true \
  --from-literal=Telemetry__OtlpEndpoint=http://<collector service>.<namespace>.svc.cluster.local:4317
kubectl rollout restart -n rockbot deploy/host deploy/bridge deploy/web
```

The service names are `rockbot-host`, `rockbot-bridge` and `rockbot-web`, in service namespace
`rockbot`; set `Telemetry__ServiceName` to change one. What they send:

- **Traces.** Each run is an `invoke_agent rockbot` span (`gen_ai.conversation.id` = the session),
  with a `chat <alias>` span per model call and an `execute_tool <name>` span per tool call
  (OpenTelemetry GenAI conventions). HTTP spans carry the trace on into the bridge and out to MCP
  servers, agents and model providers.
- **Metrics.** `gen_ai.client.token.usage` and `gen_ai.client.operation.duration` per model call;
  `rockbot.model.cost`, `rockbot.model.prompt.size`; per run `rockbot.runs`, `rockbot.runs.active`,
  `rockbot.run.duration`, `rockbot.run.tokens`, `rockbot.run.model_calls`, `rockbot.run.tool_calls`;
  `rockbot.tool.calls` and `rockbot.tool.duration`; `rockbot.spawns`, `rockbot.compactions`; in the
  bridge `rockbot.bridge.calls`, `rockbot.bridge.call.duration` (MCP servers and A2A agents) and
  `rockbot.bridge.approvals`; plus ASP.NET Core and HttpClient metrics. `rockbot.model` is the model
  alias; `rockbot.session.kind` is user, run, schedule, a2a or operations. Durations are in seconds.
- **Logs**, with their formatted messages (ASP.NET Core's per-request lines only from warnings up).

The policy `rockbot-v2-telemetry` in `40-network-policy.yaml` lets the Host and the web server
reach ports 4317 and 4318 of any pod in the cluster; the sandbox sends nothing.

## The Grafana dashboard

A Grafana dashboard for all of it is in
[`deploy/grafana/`](https://github.com/MarimerLLC/rockbot/tree/main/deploy/grafana)
([README](https://github.com/MarimerLLC/rockbot/blob/main/deploy/grafana/README.md)): `rockbot-v2.json` shows what a
RockBot v2 instance sends with telemetry on (see [Kubernetes](kubernetes), Telemetry): runs, models and cost, tools, the bridge's calls to MCP servers
and A2A agents, approvals, logs and traces.

It expects the collector to send metrics to Prometheus, logs to Loki and traces to Tempo (for
example Grafana Alloy). Import it in Grafana (Dashboards, New, Import) and pick the three data
sources when asked. The `namespace` variable is the instance's OpenTelemetry service namespace
(`rockbot`): Prometheus `job` and Loki `service_name` read `rockbot/rockbot-host`,
`rockbot/rockbot-bridge` and `rockbot/rockbot-web`.

To change it, edit it in Grafana, then export it (Share, Export, "Export for sharing externally")
so the data sources stay inputs, and replace this file.

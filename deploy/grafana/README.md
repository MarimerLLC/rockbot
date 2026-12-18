# Grafana dashboard

`rockbot-v2.json` shows what a RockBot v2 instance sends with telemetry on (see
`deploy/k8s/README.md`, Telemetry): runs, models and cost, tools, the bridge's calls to MCP servers
and A2A agents, approvals, logs and traces.

It expects the collector to send metrics to Prometheus, logs to Loki and traces to Tempo (for
example Grafana Alloy). Import it in Grafana (Dashboards, New, Import) and pick the three data
sources when asked. The `namespace` variable is the instance's OpenTelemetry service namespace
(`rockbot`): Prometheus `job` and Loki `service_name` read `rockbot/rockbot-host`,
`rockbot/rockbot-bridge` and `rockbot/rockbot-web`.

To change it, edit it in Grafana, then export it (Share, Export, "Export for sharing externally")
so the data sources stay inputs, and replace this file.

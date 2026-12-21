# Running RockBot on Kubernetes

The same three containers as `compose.yaml`, plus the web MCP server, in the `rockbot` namespace. They share it with the MCP servers and agents they call. Every
v2 resource carries the label `app.kubernetes.io/name: rockbot-v2`, and the network policies select only
those pods:

| Pod | Holds | Reaches |
|---|---|---|
| `host` (the agent) | tokens only | the bridge and the sandbox |
| `sandbox` (model-written code) | tokens only | the bridge (MCP search and call) |
| `bridge` | every key, the OAuth tokens, the operations ledger | the world |
| `web` (web_search, web_fetch, render_html, headless Chromium) | its Brave key only | the public internet, not the cluster |

`40-network-policy.yaml` enforces the last column; the cluster's network plugin must enforce
NetworkPolicy (k3s does). No pod mounts a service-account token. Two tailscale Ingresses
(`50-ingress.yaml`) expose them: `rockbot` serves the web UI, and passes `/mcp-oauth` to the Host
for the browser's return from an MCP sign-in; `rockbothost-api` is the Host's API, for the CLI
and AG-UI clients. Clients of the Host need its access token, but the UI holds that token itself, so by default anyone who can reach the UI on the
tailnet can use the agent. Set `Auth__*` in the `rockbot-v2-ui` Secret to require a Google sign-in.

- The Host admits connections from the `tailscale` namespace only. With another ingress
  controller, change that rule in an overlay.
- Inbound A2A (`Bridge:Inbound:Port`) is not exposed yet: it needs a Service port and an
  ingress rule first.

## 1. Images

Build from the repository root and push to a registry the cluster can pull from:

```bash
for c in host bridge sandbox; do
  C=$(echo ${c:0:1} | tr a-z A-Z)${c:1}
  docker build --platform linux/amd64 -f src/RockBot.$C/Dockerfile -t REGISTRY/rockbot-$c:TAG .
  docker push REGISTRY/rockbot-$c:TAG
done
docker build --platform linux/amd64 -f servers/RockBot.Web/Dockerfile -t REGISTRY/rockbot-web:TAG .
docker push REGISTRY/rockbot-web:TAG
docker build --platform linux/amd64 -f ui/RockBot.Ui/Dockerfile -t REGISTRY/rockbot-ui:TAG .
docker push REGISTRY/rockbot-ui:TAG
```

Or use a release's images: `ghcr.io/marimerllc/rockbot-{host,bridge,sandbox,web,ui}:<version>`.

## 2. Secrets

Create the namespace first (`kubectl apply -f 00-namespace.yaml`), then four Secrets, a fifth for the web server and a sixth for the web UI. The keys
are environment variable names; the `rockbot-v2-*` token values are random strings you make
(for example `openssl rand -base64 32`), and each pair must match.

| Secret | Keys |
|---|---|
| `rockbot-v2-host` | `Host__AccessToken` (your clients'), `Bridge__Token` (= bridge `Bridge__HostToken`), `Sandbox__Token` (= sandbox `Sandbox__Token`); optional `Kernel__DefaultModel`, `Kernel__HomeTimeZone`, `Host__OAuthRedirectUri` (`https://<the ingress host>/mcp-oauth/callback`) |
| `rockbot-v2-sandbox` | `Sandbox__Token`, `ROCKBOT_BRIDGE_TOKEN` (= bridge `Bridge__SandboxToken`); optional `Sandbox__BridgeToken` (= bridge `Bridge__Workspace__Token`) |
| `rockbot-v2-bridge` | `Bridge__HostToken`, `Bridge__SandboxToken`; `Bridge__Workspace__Token` for servers with `Files`; for each model you use, `Bridge__Models__strong__ApiKey` or `Bridge__Models__local__Endpoint` (and `Bridge__Models__local__ApiKey` if the server wants one); for `rb decide`, `Bridge__Decision__Endpoint`, `Bridge__Decision__Deployment` and `Bridge__Decision__ApiKey` |
| `rockbot-v2-web` (optional) | `Web__ApiKey` (a random string; the bridge sends it), `Web__BraveApiKey` (a [Brave Search API](https://brave.com/search/api/) key; without it there is no `web_search`) |
| `rockbot-v2-ui` | `Host__AccessToken` (the same value as the Host's); optional `Auth__*` to require a Google sign-in |
| `rockbot-v2-bridge-config` | `bridge.json`: servers, agents, push and autonomy rules (template: `config/bridge.example.json`) |

To give the agent the web server, add it to `bridge.json`:

```json
"web": {
  "Url": "http://web:8080/mcp",
  "Headers": { "Authorization": "Bearer <Web__ApiKey>" },
  "Files": { "Uploads": { "render_html": "files" }, "InlineMaxBytes": 20971520 }
}
```

`render_html` screenshots workspace HTML files. The web server has no staging endpoint, so the
bridge sends the files inline (`InlineMaxBytes`); it needs the bridge's `Bridge__Workspace__Token`
to read them from the sandbox.

The bridge rereads `bridge.json` when the Secret changes. The kubelet takes a minute or two to
update a mounted Secret.

## 3. Apply

Point the images at your registry in an overlay of your own, outside the repository:

```yaml
# my-overlay/kustomization.yaml
resources: [<path to>/deploy/k8s]
images:
  - { name: rockbot-host, newName: REGISTRY/rockbot-host, newTag: TAG }
  - { name: rockbot-bridge, newName: REGISTRY/rockbot-bridge, newTag: TAG }
  - { name: rockbot-sandbox, newName: REGISTRY/rockbot-sandbox, newTag: TAG }
  - { name: rockbot-web, newName: REGISTRY/rockbot-web, newTag: TAG }
  - { name: rockbot-ui, newName: REGISTRY/rockbot-ui, newTag: TAG }
```

```bash
kubectl apply -k my-overlay
kubectl rollout status -n rockbot deploy/bridge deploy/sandbox deploy/host deploy/web deploy/ui
```

To upgrade, push a new tag, change it in the overlay and apply again. The Deployments use the
`Recreate` strategy, because each data volume is ReadWriteOnce.

## Telemetry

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

A Grafana dashboard for all of it is in deploy/grafana/.

The policy `rockbot-v2-telemetry` in `40-network-policy.yaml` lets the Host and the web server
reach ports 4317 and 4318 of any pod in the cluster; the sandbox sends nothing.

## 4. Check

```bash
# The sandbox reaches the bridge and nothing else:
kubectl exec -n rockbot deploy/sandbox -- curl -s -m 5 http://bridge:8080/health        # 200
kubectl exec -n rockbot deploy/sandbox -- curl -s -m 5 https://example.com || echo blocked
# The servers the bridge connected to:
kubectl exec -n rockbot deploy/sandbox -- rb mcp search
kubectl logs -n rockbot deploy/bridge | grep 'Connected to MCP server'
```

Open the web UI at the `rockbot` Ingress's address. Use the CLI against the `rockbothost-api`
Ingress's address (`ROCKBOT_URL`, `ROCKBOT_TOKEN`), or
`kubectl port-forward -n rockbot svc/host 5295:8080`. `rockbot signin <server>` (or Sign in in
the web UI) opens the server's sign-in; the browser returns to `Host__OAuthRedirectUri`, which
must be `https://<the rockbot Ingress's address>/mcp-oauth/callback`: a sign-in the web UI starts
reaches the Host by its in-cluster name, so the Host can't work the address out itself.

Upgrading a cluster whose `rockbot` address served the Host and its old plain web client:
point `ROCKBOT_URL` at `rockbothost-api` instead, and delete the old UI Ingress, which
`kubectl apply` leaves in place: `kubectl delete ingress -n rockbot rockbot-v2-ui`.

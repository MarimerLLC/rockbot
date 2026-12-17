# Running mini-RockBot on Kubernetes

The same three containers as `compose.yaml`, plus the web MCP server, in their own namespace
(`minirockbot`):

| Pod | Holds | Reaches |
|---|---|---|
| `host` (the agent) | tokens only | the bridge and the sandbox |
| `sandbox` (model-written code) | tokens only | the bridge (MCP search and call) |
| `bridge` | every key, the OAuth tokens, the operations ledger | the world |
| `web` (web_search, web_fetch, headless Chromium) | its Brave key only | the public internet, not the cluster |

`40-network-policy.yaml` enforces the last column; the cluster's network plugin must enforce
NetworkPolicy (k3s does). No pod mounts a service-account token. Only the Host is exposed,
through a tailscale Ingress (`50-ingress.yaml`); every client still needs its access token.

- The Host admits connections from the `tailscale` namespace only. With another ingress
  controller, change that rule in an overlay.
- Inbound A2A (`Bridge:Inbound:Port`) is not exposed yet: it needs a Service port and an
  ingress rule first.

## 1. Images

Build from the repository root and push to a registry the cluster can pull from:

```bash
for c in host bridge sandbox; do
  C=$(echo ${c:0:1} | tr a-z A-Z)${c:1}
  docker build --platform linux/amd64 -f src/MiniRockBot.$C/Dockerfile -t REGISTRY/minirockbot-$c:TAG .
  docker push REGISTRY/minirockbot-$c:TAG
done
docker build --platform linux/amd64 -f servers/MiniRockBot.Web/Dockerfile -t REGISTRY/minirockbot-web:TAG .
docker push REGISTRY/minirockbot-web:TAG
```

## 2. Secrets

Create the namespace first (`kubectl apply -f 00-namespace.yaml`), then four Secrets, and a fifth for the web server. The keys
are environment variable names; the `minirockbot-*` token values are random strings you make
(for example `openssl rand -base64 32`), and each pair must match.

| Secret | Keys |
|---|---|
| `minirockbot-host` | `Host__AccessToken` (your clients'), `Bridge__Token` (= bridge `Bridge__HostToken`), `Sandbox__Token` (= sandbox `Sandbox__Token`); optional `Kernel__DefaultModel`, `Kernel__HomeTimeZone`, `Host__OAuthRedirectUri` (`https://<the ingress host>/mcp-oauth/callback`) |
| `minirockbot-sandbox` | `Sandbox__Token`, `MINIROCKBOT_BRIDGE_TOKEN` (= bridge `Bridge__SandboxToken`); optional `Sandbox__BridgeToken` (= bridge `Bridge__Workspace__Token`) |
| `minirockbot-bridge` | `Bridge__HostToken`, `Bridge__SandboxToken`; `Bridge__Workspace__Token` for servers with `Files`; for each model you use, `Bridge__Models__strong__ApiKey` or `Bridge__Models__local__Endpoint` (and `Bridge__Models__local__ApiKey` if the server wants one) |
| `minirockbot-web` (optional) | `Web__ApiKey` (a random string; the bridge sends it), `Web__BraveApiKey` (a [Brave Search API](https://brave.com/search/api/) key; without it there is no `web_search`) |
| `minirockbot-bridge-config` | `bridge.json`: servers, agents, push and autonomy rules (template: `config/bridge.example.json`) |

To give the agent the web server, add it to `bridge.json`:

```json
"web": { "Url": "http://web:8080/mcp", "Headers": { "Authorization": "Bearer <Web__ApiKey>" } }
```

The bridge rereads `bridge.json` when the Secret changes. The kubelet takes a minute or two to
update a mounted Secret.

## 3. Apply

Point the images at your registry in an overlay of your own, outside the repository:

```yaml
# my-overlay/kustomization.yaml
resources: [<path to>/deploy/k8s]
images:
  - { name: minirockbot-host, newName: REGISTRY/minirockbot-host, newTag: TAG }
  - { name: minirockbot-bridge, newName: REGISTRY/minirockbot-bridge, newTag: TAG }
  - { name: minirockbot-sandbox, newName: REGISTRY/minirockbot-sandbox, newTag: TAG }
  - { name: minirockbot-web, newName: REGISTRY/minirockbot-web, newTag: TAG }
```

```bash
kubectl apply -k my-overlay
kubectl rollout status -n minirockbot deploy/bridge deploy/sandbox deploy/host deploy/web
```

To upgrade, push a new tag, change it in the overlay and apply again. The Deployments use the
`Recreate` strategy, because each data volume is ReadWriteOnce.

## 4. Check

```bash
# The sandbox reaches the bridge and nothing else:
kubectl exec -n minirockbot deploy/sandbox -- curl -s -m 5 http://bridge:8080/health        # 200
kubectl exec -n minirockbot deploy/sandbox -- curl -s -m 5 https://example.com || echo blocked
# The servers the bridge connected to:
kubectl exec -n minirockbot deploy/sandbox -- rb mcp search
kubectl logs -n minirockbot deploy/bridge | grep 'Connected to MCP server'
```

Then use the CLI against the Ingress's address (`MINIROCKBOT_URL`, `MINIROCKBOT_TOKEN`), or
`kubectl port-forward -n minirockbot svc/host 5295:8080`. `minirockbot signin <server>` opens
the server's sign-in; the browser returns to `Host__OAuthRedirectUri`.

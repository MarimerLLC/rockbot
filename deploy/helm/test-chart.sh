#!/usr/bin/env bash
# Render checks for the RockBot Helm chart. Run from anywhere:
#   bash deploy/helm/test-chart.sh
# Needs only helm. CI runs it on every PR that touches deploy/helm/**
# (.github/workflows/helm-chart-check.yml).
set -euo pipefail

CHART="$(cd "$(dirname "${BASH_SOURCE[0]}")/rockbot" && pwd)"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

# The values the chart requires; everything else stays at its default.
BASE=(
  --set secrets.llm.balanced.modelId=test-model
  --set secrets.webTools.apiKey=test-web
  --set secrets.rabbitmq.password=test-rabbit
  --set rabbitmq.hostName=rabbitmq
  --set rabbitmq.userName=rockbot
)

failures=0
pass() { echo "PASS: $1"; }
fail() { echo "FAIL: $1"; failures=$((failures + 1)); }

render_secret() { helm template rockbot "$CHART" "${BASE[@]}" -s templates/secret.yaml "$@"; }

# expect_render_error <name> <message fragment> <helm args...>
expect_render_error() {
  local name="$1" fragment="$2"; shift 2
  local out
  if out="$(helm template rockbot "$CHART" "${BASE[@]}" "$@" 2>&1)"; then
    fail "$name: render succeeded, expected an error"
  elif grep -qF -- "$fragment" <<<"$out"; then
    pass "$name"
  else
    fail "$name: wrong error: $out"
  fi
}

# ── 1. lint ──────────────────────────────────────────────────────────────────
if helm lint "$CHART" "${BASE[@]}" --set secrets.extra.FORAGENT_API_KEY=bar >"$TMP/lint.txt" 2>&1; then
  pass "helm lint with secrets.extra"
else
  fail "helm lint with secrets.extra"; cat "$TMP/lint.txt"
fi

# ── 2. no extra keys: the secret renders without any ─────────────────────────
out="$(render_secret)"
if grep -q 'RabbitMq__Password:' <<<"$out" && ! grep -q 'secrets.extra' <<<"$out"; then
  pass "default render has no extra keys"
else
  fail "default render"; echo "$out"
fi

# ── 3. an extra key renders base64-encoded into the secret ───────────────────
out="$(render_secret --set secrets.extra.FORAGENT_API_KEY=bar)"
if grep -qx '  FORAGENT_API_KEY: "YmFy"' <<<"$out"; then
  pass "secrets.extra key rendered as data"
else
  fail "secrets.extra key missing from the secret"; echo "$out"
fi

# ── 4. quoted numbers keep every digit; empty and null values are skipped ────
cat >"$TMP/types.yaml" <<'EOF'
secrets:
  extra:
    NUMERIC_KEY: "12345678"
    EMPTY_KEY: ""
    NULL_KEY: null
EOF
out="$(render_secret -f "$TMP/types.yaml")"
if grep -qx '  NUMERIC_KEY: "MTIzNDU2Nzg="' <<<"$out"; then
  pass "quoted numeric value encodes exactly"
else
  fail "quoted numeric value"; echo "$out"
fi
if ! grep -qE 'EMPTY_KEY|NULL_KEY' <<<"$out"; then
  pass "empty and null values skipped"
else
  fail "empty or null value rendered"; echo "$out"
fi

# An unquoted number would come back as float64 (12345678 → "1.2345678e+07"): refused.
cat >"$TMP/unquoted.yaml" <<'EOF'
secrets:
  extra:
    NUMERIC_KEY: 12345678
EOF
expect_render_error "unquoted numeric value refused" "must be a string" -f "$TMP/unquoted.yaml"

# ── 5. a key the chart renders itself is refused, in any letter case ─────────
# (.NET configuration keys are case-insensitive, so rabbitmq__password is the same setting)
for key in RabbitMq__Password rabbitmq__password LLM__Balanced__ApiKey llm__balanced__apikey \
           AzureFoundry__ClientSecret GITHUB_TOKEN github_token; do
  expect_render_error "reserved key $key refused" "is a key the chart renders itself" \
    --set "secrets.extra.$key=x"
done

# Every key the chart renders itself must be on the reserved list, so render one with
# every optional block switched on and try each of its keys as an extra key.
cat >"$TMP/all.yaml" <<'EOF'
blazor: { auth: { enabled: true, google: { clientId: x }, allowedEmails: [a@example.com] } }
agui: { enabled: true, auth: { enabled: true, ticketKeyFromSecret: true, allowedEmails: [a@example.com], audiences: [x] } }
openrouterMcp: { enabled: true }
azureFoundryMcp: { enabled: true }
agent: { decisionModel: { endpoint: https://d.example, deployment: d } }
secrets:
  auth: { google: { clientSecret: x } }
  agui: { ticketKey: x }
  openRouter: { apiKey: x }
  azureFoundry: { tenantId: x, clientId: x, clientSecret: x }
  approvalPush: { token: x }
  notifications: { ntfyToken: x }
  embedding: { endpoint: https://e.example, model: m, apiKey: x }
  llm:
    provider: OpenAI
    gitHubToken: x
    balanced: { provider: OpenAI, endpoint: https://b.example, apiKey: x, reasoningEffort: low, verbosity: low, supportsImageInput: true }
    balancedModels:
      - { provider: OpenAI, endpoint: https://b.example, apiKey: x, modelId: m, verbosity: low, supportsImageInput: true }
    low: { provider: OpenAI, endpoint: https://l.example, apiKey: x, modelId: m, reasoningEffort: low, verbosity: low, supportsImageInput: true }
    high: { provider: OpenAI, endpoint: https://h.example, apiKey: x, modelId: m, reasoningEffort: low, verbosity: low, supportsImageInput: true }
    endpoint: https://legacy.example
    apiKey: x
    modelId: m
EOF
fixed_keys="$(render_secret -f "$TMP/all.yaml" \
  | awk '/^data:/ { d = 1; next } /^[^ #]/ { d = 0 } d && /^  [A-Za-z0-9_]+:/ { sub(/:.*/, ""); sub(/^ +/, ""); print }' \
  | sort -u)"
unreserved=""
for key in $fixed_keys; do
  if helm template rockbot "$CHART" "${BASE[@]}" -f "$TMP/all.yaml" -s templates/secret.yaml \
       --set "secrets.extra.$key=x" >/dev/null 2>&1; then
    unreserved="$unreserved $key"
  fi
done
if [ -z "$unreserved" ] && [ "$(wc -w <<<"$fixed_keys")" -gt 30 ]; then
  pass "every fixed key ($(wc -w <<<"$fixed_keys")) is reserved"
else
  fail "fixed keys not on the reserved list in secret.yaml:${unreserved:- (only $(wc -w <<<"$fixed_keys") keys rendered)}"
fi

# ── 6. a key that isn't an environment variable name is refused ──────────────
cat >"$TMP/badname.yaml" <<'EOF'
secrets:
  extra:
    bad-name: x
EOF
expect_render_error "invalid env var name refused" "is not a valid environment variable name" \
  -f "$TMP/badname.yaml"

# ── 7. extra keys with secrets.create=false fail instead of vanishing ────────
expect_render_error "secrets.extra with create=false refused" "only rendered when secrets.create=true" \
  --set secrets.create=false --set secrets.existingSecretName=mine \
  --set secrets.extra.FORAGENT_API_KEY=bar

# ── 8. the agent still loads the whole secret with envFrom ───────────────────
out="$(helm template rockbot "$CHART" "${BASE[@]}" -s templates/agent/deployment.yaml)"
if grep -A1 -- '- secretRef:' <<<"$out" | grep -q 'name: rockbot-secrets'; then
  pass "agent envFrom secretRef rockbot-secrets"
else
  fail "agent no longer loads rockbot-secrets with envFrom"
fi

# ── 9. approval push (#881): off by default, a topic required, the link falls back ──
render_configmap() { helm template rockbot "$CHART" "${BASE[@]}" -s templates/configmap.yaml "$@"; }
out="$(render_configmap)"
if grep -qx '  AgentHost__ConsequentialActionGate__Push__Enabled: "false"' <<<"$out" \
   && ! grep -q 'Push__Topic' <<<"$out"; then
  pass "approval push off by default"
else
  fail "approval push default render"; echo "$out"
fi
expect_render_error "approval push without a topic refused" "agent.approvalPush.topic is required" \
  --set agent.approvalPush.enabled=true
out="$(render_configmap --set agent.approvalPush.enabled=true --set agent.approvalPush.topic=approvals \
  --set blazor.auth.publicBaseUrl=https://rb.example --set 'agent.approvalPush.origins={scheduled,user-turn}' \
  --set agent.approvalPush.quietHoursStart=22:00 --set agent.approvalPush.quietHoursEnd=07:00)"
if grep -qx '  AgentHost__ConsequentialActionGate__Push__Topic: "approvals"' <<<"$out" \
   && grep -qx '  AgentHost__ConsequentialActionGate__Push__LinkUrl: "https://rb.example"' <<<"$out" \
   && grep -qx '  AgentHost__ConsequentialActionGate__Push__Origins__1: "user-turn"' <<<"$out" \
   && grep -qx '  AgentHost__ConsequentialActionGate__Push__QuietHoursEnd: "07:00"' <<<"$out"; then
  pass "approval push renders its settings"
else
  fail "approval push settings"; echo "$out"
fi
out="$(render_secret --set secrets.approvalPush.token=tk)"
if grep -qx '  AgentHost__ConsequentialActionGate__Push__Token: "dGs="' <<<"$out"; then
  pass "approval push token in the secret"
else
  fail "approval push token missing from the secret"; echo "$out"
fi

# ── 10. user notifications (#896): off by default, an alerts topic required ──
out="$(render_configmap)"
if grep -qx '  AgentHost__Notifications__Enabled: "false"' <<<"$out" \
   && grep -qx '  AgentHost__Notifications__Ntfy__Enabled: "false"' <<<"$out" \
   && ! grep -q 'Notifications__Ntfy__Topic' <<<"$out" \
   && ! grep -q 'Notifications__Route__' <<<"$out"; then
  pass "notifications off by default"
else
  fail "notifications default render"; echo "$out"
fi
expect_render_error "ntfy sink without a topic refused" "agent.notifications.ntfy.topic is required" \
  --set agent.notifications.ntfy.enabled=true
out="$(render_configmap --set agent.notifications.enabled=true --set agent.notifications.ntfy.enabled=true \
  --set agent.notifications.ntfy.topic=alerts --set 'agent.notifications.route={discord,ntfy}' \
  --set agent.notifications.routeMode=all --set agent.notifications.quietHoursStart=22:00 \
  --set agent.notifications.quietHoursEnd=07:00 --set agent.notifications.maxPerHour=5)"
if grep -qx '  AgentHost__Notifications__Enabled: "true"' <<<"$out" \
   && grep -qx '  AgentHost__Notifications__Ntfy__Topic: "alerts"' <<<"$out" \
   && grep -qx '  AgentHost__Notifications__Route__0: "discord"' <<<"$out" \
   && grep -qx '  AgentHost__Notifications__Route__1: "ntfy"' <<<"$out" \
   && grep -qx '  AgentHost__Notifications__RouteMode: "all"' <<<"$out" \
   && grep -qx '  AgentHost__Notifications__QuietHoursStart: "22:00"' <<<"$out" \
   && grep -qx '  AgentHost__Notifications__MaxPerHour: "5"' <<<"$out" \
   && ! grep -q 'Notifications__Ntfy__Server' <<<"$out"; then
  pass "notifications render their settings"
else
  fail "notifications settings"; echo "$out"
fi
out="$(render_configmap --set agent.approvalPush.enabled=true --set agent.approvalPush.topic=approvals)"
if grep -qx '  AgentHost__ConsequentialActionGate__Push__Topic: "approvals"' <<<"$out" \
   && grep -qx '  AgentHost__Notifications__Ntfy__Enabled: "false"' <<<"$out"; then
  pass "approval push alone still renders unchanged"
else
  fail "approval push alone"; echo "$out"
fi
out="$(render_secret --set secrets.notifications.ntfyToken=tk)"
if grep -qx '  AgentHost__Notifications__Ntfy__Token: "dGs="' <<<"$out"; then
  pass "notifications ntfy token in the secret"
else
  fail "notifications ntfy token missing from the secret"; echo "$out"
fi

echo
if [ "$failures" -gt 0 ]; then
  echo "$failures check(s) failed"
  exit 1
fi
echo "All chart checks passed"

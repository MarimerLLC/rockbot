#!/usr/bin/env bash
# Writes .env from .env.example with fresh random tokens. Add your model keys to it afterwards.
# Leaves an existing .env alone.
set -euo pipefail
cd "$(dirname "$0")/.."

if [ -e .env ]; then
  echo ".env already exists; not changing it." >&2
  exit 1
fi

token() { head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n'; }

# tr: a Windows checkout may have CRLF line ends, which would stop the patterns matching.
tr -d '\r' < .env.example | sed -e "s/^MINIROCKBOT_ACCESS_TOKEN=$/MINIROCKBOT_ACCESS_TOKEN=$(token)/" \
    -e "s/^MINIROCKBOT_BRIDGE_HOST_TOKEN=$/MINIROCKBOT_BRIDGE_HOST_TOKEN=$(token)/" \
    -e "s/^MINIROCKBOT_SANDBOX_TOKEN=$/MINIROCKBOT_SANDBOX_TOKEN=$(token)/" \
    -e "s/^MINIROCKBOT_BRIDGE_SANDBOX_TOKEN=$/MINIROCKBOT_BRIDGE_SANDBOX_TOKEN=$(token)/" \
    -e "s/^MINIROCKBOT_SANDBOX_BRIDGE_TOKEN=$/MINIROCKBOT_SANDBOX_BRIDGE_TOKEN=$(token)/" \
    > .env
chmod 600 .env
echo "Wrote .env. Add ANTHROPIC_API_KEY (or LOCAL_MODEL_ENDPOINT) to it, then: docker compose up -d --build"
echo "Your CLI's token is MINIROCKBOT_ACCESS_TOKEN in .env."

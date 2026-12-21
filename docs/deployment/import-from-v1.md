---
title: Importing from RockBot v1
parent: Deployment
nav_order: 3
---

# Importing from RockBot v1

A one-time copy of RockBot v1's long-term knowledge into v2's workspace: its live memories, skills,
profile documents and knowledge graph, converted to markdown. It shortcuts phase 6's question of
moving RockBot's data. RockBot's own files are only read. See
[`tools/rockbot-import/README.md`](https://github.com/MarimerLLC/rockbot/blob/main/tools/rockbot-import/README.md).

`convert.py` does the conversion with the standard library only, so it runs in v2's sandbox.
What it writes, and what it leaves out, is in its header comment. Nothing it writes is in v2's
prompt until a curation run indexes it in `memory/MEMORY.md`.

## Runbook (Kubernetes)

Set the RockBot agent's namespace and deployment first (`kubectl get deploy -A | grep -i rockbot`).

```bash
RB_NS=rockbot RB_DEPLOY=rockbot-agent
SANDBOX=$(kubectl -n rockbot get pod -l app.kubernetes.io/component=sandbox -o name | head -1)

# 1. Back up v2's workspace.
kubectl -n rockbot exec "$SANDBOX" -- tar czf - -C /work . > rockbot-work-$(date +%Y%m%d%H%M).tgz

# 2. Copy RockBot's agent directory (read-only for RockBot) into the sandbox's /tmp.
kubectl -n "$RB_NS" exec deploy/"$RB_DEPLOY" -c agent -- sh -c \
  'cd /data/agent && tar czf - --exclude=.embeddings memory skills knowledge-graph $(ls *.md 2>/dev/null)' \
  | kubectl -n rockbot exec -i "$SANDBOX" -- sh -c 'rm -rf /tmp/rb && mkdir -p /tmp/rb && tar xzf - -C /tmp/rb'

# 3. Convert straight into the workspace.
kubectl -n rockbot exec -i "$SANDBOX" -- sh -c 'cat > /tmp/convert.py' < tools/rockbot-import/convert.py
kubectl -n rockbot exec "$SANDBOX" -- python3 -I /tmp/convert.py /tmp/rb /work
kubectl -n rockbot exec "$SANDBOX" -- rm -rf /tmp/rb /tmp/convert.py
```

The container name (`-c agent`) and the directory list may differ by RockBot release; tar warns
and goes on when a directory is missing.

## Curation

Then give v2 one run (a strong model), for example from the CLI or web client:

> RockBot's knowledge has been copied into your workspace: see rockbot-import/README.md. Go
> through memory/rockbot/ and keep what is still true and useful: merge it into your own memory
> files and index it in memory/MEMORY.md, keeping that index short. Fold anything durable about
> me from rockbot-import/profile/ into AGENTS.md. Adapt any skill in rockbot-import/skills/ that
> you would use into skills/. Then tell me what you kept, what you dropped and why, and delete
> rockbot-import/ once you are done with it.

To undo, restore the backup from step 1.

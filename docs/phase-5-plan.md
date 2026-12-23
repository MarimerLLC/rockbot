---
title: "Phase 5 plan: side by side with RockBot"
parent: Project history
nav_order: 7
---

# Phase 5 plan: side by side with RockBot

**Status: closed 2026-12-18, when v2 replaced v1.** 5.1 and 5.2 were done on 2026-12-12 (results
in the [scorecard](scorecard.md)). 5.3 began on 2026-12-14 and was not finished: see
[how it ended](#how-it-ended). The rest of this page is the plan as it was written.

Phase 5 of the design in RockBot's
[design/mini-rockbot.md](design/mini-rockbot.md):
mini-RockBot beside RockBot, against the same MCP servers, read-only tools first, the full
checklist and a scorecard. Phases 1–4 ran against test servers and test agents only; this phase
uses real accounts, so nearly every step needs Rocky.

## How it ended

Rocky chose to replace v1 before the week of briefings was over. v2 took over v1's address and
v1's agent was stopped on 2026-12-18 UTC (the evening of December 17 in Chicago). That decision was
phase 6, so phase 6 is done too.

| Stage | Outcome |
|---|---|
| 5.1 | Done 2026-12-12 |
| 5.2 | Done 2026-12-12: eight read-only tasks, three agents, the same facts from each |
| 5.3 | Started, not finished: v2's briefing ran on four mornings (December 14–17) before v1 stopped, not a week of weekdays |
| 5.4 | Partly done: the scorecard has the results and v2's costs, but no briefing comparison |

- **The briefing comparison (item 21) has no result.** No day-by-day verdict was recorded and v1's
  costs were not collected, so it is neither a pass nor a fail. With v1 stopped, it can't be
  finished as planned.
- **The read-only stretch was short.** Rocky allowed writes server by server from 2026-12-14, each
  behind the approval gate, and v2's briefing prompt changed on December 14 and 15. From then on
  it was no longer a copy of v1's.
- **What live use has shown since** is in the
  [scorecard](scorecard.md#live-use-after-the-side-by-side-run), along with the items that have
  still only passed on test servers.

## Goal

| # | Scenario | Passes when |
|---|---|---|
| 1–20 | The checklist again, where it can run against real servers | As before, on real data |
| 21 | The daily briefing patrol, side by side with RockBot | Same quality at equal or lower cost; the model used is recorded |

Phase 6 (decide: continue toward replacing RockBot, fold the lessons back into RockBot, or stop)
takes its evidence from this phase.

## Where it runs

**Its own namespace, `minirockbot`, on lhotkalake** (Rocky, 2026-12-12). The Compose services map
onto Deployments; the sandbox's "no route out" becomes a NetworkPolicy, which k3s enforces; each
data directory gets a PersistentVolumeClaim. Manifests live in `deploy/k8s/` with placeholders
for anything that names Rocky's network. They are applied by hand with `kubectl apply`, like
SocialAgent and Foragent, not through Fleet.

It shares no volume or OAuth grant with RockBot. It signs in to each OAuth server with its own
grant (`minirockbot signin`), so it can't disturb RockBot's tokens. Static keys for servers that
use one (an API key or a header) are copied from RockBot's secrets into mini's own Secret; the
values never appear in the repository or a log.

## What it connects to

- **MCP servers, read-only at first** (`AllowedTools` in mini's own bridge config):
  - Adjutant (mail and calendar), with its own OAuth grant.
  - todo and scheduler.
  - GitHub.
  - OneDrive (both accounts) and owntracks. The OneDrive servers write files to a folder linked to
    RockBot's shared drive, so tools that hand back a file may not work for mini. That is
    recorded, not fixed, in this phase.
- **Models:** both, scored separately as before. `strong` is Claude Sonnet 5.5, on the test key
  Rocky has allowed until about 2026-12-26. `local` is qwen4, served from one machine over the
  tailnet; the run records its downtime.
- **Push:** a real ntfy topic, with the phone subscribed.
- **A2A:** SocialAgent as an outbound agent (the briefing asks it for social activity), with its
  key copied from RockBot's secrets.
## Stages

| Stage | Contents | Checklist |
|---|---|---|
| 5.1 | Manifests for the `minirockbot` namespace; images; connect the real servers read-only; sign in; push to the phone. Fixes only for what breaks against real servers | — |
| 5.2 | The checklist items that can run on real data, by hand or with the runner pointed at the live stack (read-only steps only); compare with RockBot on the same requests | 1–20 |
| 5.3 | Item 21: RockBot's daily briefing copied into mini (same prompt, same hour), for a week, beside RockBot's | 21 |
| 5.4 | The scorecard: what passed, the cost of each, the briefing comparison; the input to phase 6 | — |

## Item 21 in detail

- RockBot's briefing copied: the same prompt, the same hour (weekday mornings), for a week of
  weekdays. The prompt stays out of this repository; it lives in mini's data on the cluster.
- Two differences, because phase 5 is read-only: mini's copy leaves out the step that deletes
  spam, and it covers only the sources mini can reach (no Teams bridge). The comparison judges the
  sections both can produce.
- **Quality:** Rocky reads both briefings each day and marks which is better, or equal, and why.
  The runner can't judge this.
- **Cost:** mini's `/usage` and RockBot's usage ledger, per run, with the model each used.
  RockBot's cost series (#844–#848) showed how a patrol's cost can drift; the comparison uses
  cached-input pricing on both sides.
- **Tokens and calls** per run, from both ledgers.

## Privacy

This repository is public. Real data never enters it: the scorecard records pass or fail,
counts, costs and models, and describes behaviour in general terms. Transcripts, briefings and
anything from a real mailbox or calendar stay on the machine that ran them.

## What needs Rocky

Decided on 2026-12-12: where it runs, the models, the servers, the briefing. Still his:

- The sign-ins (his accounts, in a browser) and a real ntfy topic on his phone.
- Reading both briefings each weekday for a week.
- When, and for which servers, writes are allowed.
## Not in phase 5

- Writes to real accounts during the read-only stretch.
- Replacing RockBot, or moving RockBot's data: that is phase 6's decision.
- Exposing inbound A2A beyond the machine (a host name and TLS), unless Rocky wants it tested.

## Risks

1. **Both agents act on the same accounts.** Read-only tools first, and writes only through the
   gate, keep mini from changing what RockBot relies on.
2. **Real servers differ from the test ones** (slower, larger results, other schemas). That is
   what this phase is for; fixes follow the same rule as before (scaffolding only on evidence).
3. **qwen4 availability.** Downtime is recorded, not scored as failure.

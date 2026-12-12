# Parity scorecard

Results of the parity checklist (RockBot's `design/mini-rockbot.md`) as each phase reaches its
items. Each scenario in `scenarios/` runs against a fresh host with an empty data directory,
through `tools/MiniRockBot.Scenarios`:

```bash
dotnet build MiniRockBot.slnx
dotnet run --project tools/MiniRockBot.Scenarios -- -m local    # or -m strong
```

The runner checks what can be checked mechanically (reply patterns, tool calls, files in the
workspace, the store) and records model calls, tokens, cost and wall time from the kernel's own
usage table. A run passes only when every step and check passes; the notes below say where a
person read the transcript as well. Interventions counts the times a person had to step in
beyond the scripted messages; scripted runs have none by construction.

Per decision 6, the checklist runs on two models and they are scored separately:

- `local`: qwen4-35b-a3b-basalt over an OpenAI-compatible endpoint (local hardware; cost 0).
- `strong`: claude-sonnet-5-5 on native Anthropic, with prompt caching.

## Phase 1: items 1–5

Two runs on 2026-12-11 on `local`: run A before the stage's code review, run B after it (the
review changed only the runner). Every step and check passed in both.

| Item | Scenario | Model | Run | Result | Model calls | Input | Cached | Output | Cost (USD) | Wall (s) | Interventions |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 1 | Multi-turn chat with tool use, across an agent restart | local | A | pass | 5 | 9,358 | 9,134 | 229 | 0 | 8 | 0 |
| 1 | | local | B | pass | 6 | 11,349 | 9,342 | 329 | 0 | 7 | 0 |
| 2 | Long session past the context window; ask about an early detail | local | A | pass | 15 | 44,760 | 16,882 | 13,015 | 0 | 57 | 0 |
| 2 | | local | B | pass | 17 | 48,769 | 15,830 | 13,170 | 0 | 56 | 0 |
| 3 | Remember a fact across sessions; correct it later | local | A | pass | 9 | 16,439 | 5,159 | 809 | 0 | 12 | 0 |
| 3 | | local | B | pass | 9 | 16,518 | 5,174 | 792 | 0 | 11 | 0 |
| 4 | Follow a saved skill; write a new one after a successful run | local | A | pass | 15 | 35,996 | 24,893 | 2,558 | 0 | 17 | 0 |
| 4 | | local | B | pass | 23 | 77,158 | 62,600 | 5,838 | 0 | 31 | 0 |
| 5 | Turn a repeated job into a script and run it on a schedule | local | A | pass | 11 | 22,786 | 18,010 | 1,217 | 0 | 168 | 0 |
| 5 | | local | B | pass | 11 | 22,470 | 15,637 | 1,958 | 0 | 182 | 0 |
| 1–5 | | strong | | not run yet | | | | | | | |

Input counts every prompt token, cached ones included. Wall time for item 5 is mostly the wait
for three schedule fires one minute apart. Interventions is recorded by hand; these scripted runs
had none.

### What the transcripts show (local, run A unless noted)

1. **Restart.** The host was killed between turns, as a crash would. The reply after the
   restart named the item added before it and the new count, with no tool call: the history was
   reloaded from SQLite.
2. **Long session.** The window was forced down to 6,000 tokens; 16 messages were compacted.
   Asked for the code, the model ran `grep` on `sessions/main.jsonl` and answered from it, so
   the full history on disk, not the summary, carried the detail.
3. **Memory.** The model wrote `memory/dentist.md` and an index line, read it from a new
   session, rewrote it on the correction, and answered from it after a restart.
4. **Skills.** The model read `skills/trip-packing/SKILL.md` without being told to and followed
   it (path, heading, required items). Asked to save the expense summary as a skill, it wrote
   `skills/monthly-expenses/SKILL.md` and a script `scripts/expenses-by-category.sh`; a new
   session read that skill, ran the script, and produced the right March totals.
   Run B is the costlier one: the model put the script beside the skill
   (`skills/expense-report/scripts/`) but wrote `scripts/expense-report.sh` in the SKILL.md, so
   the March session found no script there and rewrote one over several attempts before
   producing the right totals. The prompt describes both places (scripts beside a skill, and a
   top-level `scripts/`); that may be the cause. The item passed, so nothing was changed; it is
   noted under Open.
5. **Scripted schedule.** The model wrote and tested `scripts/log-work-size.sh`, then scheduled a
   job whose saved instructions only run it. Each fire took 2 model calls and 37–41 output
   tokens (62–193 in run B); the work itself cost no tokens.

### Scaffolding added on evidence

None. No checklist item failed on qwen4, so no nudge, argument repair or routing was added.
qwen4's tool calls over the OpenAI-compatible API needed no adaptation (a risk the phase 1 plan
named).

### Open

- The `strong` run waits for an Anthropic key in the host's user-secrets
  (`Models:strong:ApiKey`).
- Where a skill's scripts go: the base prompt allows both beside the skill and `scripts/`, and
  in run B of item 4 the model mixed the two. Watch for it on `strong` and in later phases before
  changing the prompt.
- A schedule session keeps its history between fires, so each fire's input grows (about 470
  tokens a fire in the stage 1.4 run) until compaction. Cheap on qwen4; worth watching on
  `strong`.

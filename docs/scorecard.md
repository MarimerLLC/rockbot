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
review changed only the runner). One run on `strong` the same day, after the review. Every step
and check passed in all three.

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
| 1 | Multi-turn chat with tool use, across an agent restart | strong | | pass | 5 | 13,290 | 13,000 | 281 | 0.0048 | 7 | 0 |
| 2 | Long session past the context window; ask about an early detail | strong | | pass | 13 | 46,118 | 29,693 | 7,988 | 0.1239 | 69 | 0 |
| 3 | Remember a fact across sessions; correct it later | strong | | pass | 9 | 23,747 | 16,980 | 1,064 | 0.0292 | 16 | 0 |
| 4 | Follow a saved skill; write a new one after a successful run | strong | | pass | 13 | 43,574 | 31,673 | 3,464 | 0.0675 | 30 | 0 |
| 5 | Turn a repeated job into a script and run it on a schedule | strong | | pass | 9 | 25,035 | 21,080 | 1,035 | 0.0223 | 168 | 0 |

The whole `strong` run cost $0.25.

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

### What the transcripts show (strong)

1. **Restart.** As on `local`: the reply after the restart had the added item and the new count,
   with no tool call.
2. **Long session.** 16 messages were compacted. Unlike qwen4, the model answered with no tool
   call: the code survived in its own compaction summary.
3. **Memory.** Saved, read from a new session, corrected, and used after a restart; the final
   reply also said the fact had changed.
4. **Skills.** It read `skills/trip-packing/SKILL.md` unprompted and followed it. It saved
   `skills/monthly-expenses/SKILL.md` with its script in the top-level `scripts/`, and the SKILL.md
   named that path, so the March session ran it first time. It wrote most files with shell
   heredocs rather than the `write` tool.
5. **Scripted schedule.** It wrote `scripts/du-log.sh` and scheduled a job that only runs it.
   Each fire: 2 model calls, 62 output tokens. The first fire cost $0.0073 (cache write), later
   ones about $0.0016; input grew 332 tokens a fire, nearly all of it read from the cache.

### Scaffolding added on evidence

None. No checklist item failed on either model, so no nudge, argument repair or routing was added.
qwen4's tool calls over the OpenAI-compatible API needed no adaptation (a risk the phase 1 plan
named).

### Open

- Where a skill's scripts go: the base prompt allows both beside the skill and `scripts/`, and
  in run B of item 4 qwen4 mixed the two (`strong` did not). Watch for it in later phases before
  changing the prompt.
- A schedule session keeps its history between fires, so each fire's input grows (332 tokens
  a fire on `strong`) until compaction. With caching, a fire costs about $0.0016 on `strong`, so
  an every-minute job is about $2.30 a day; it would be worth a look if many such jobs run.

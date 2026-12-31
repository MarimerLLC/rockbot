---
title: Models
nav_order: 3
---

# Models

## Models, retries and fallbacks

Each model is an alias. The Host's `Models:<alias>` section says what it is: provider,
model id, context window and prices. The bridge's `Bridge:Models:<alias>` section says where
it is and which key it uses. A session, a schedule or `spawn` picks a model.

The alias is only the settings' key. What you and the model see (the model picker, the thread list,
schedules, usage, fallback notes) is the `ModelId`, so a new model shows its own name as soon as it
is configured, and conversations stay with their alias. You can pick a model by either. Two aliases
with the same `ModelId` show the alias too. Usage keeps the name of the model that made each call.

When a model call fails, the kernel does the following:

- **A transient error** (a 5xx, Anthropic's 529 overload, a timeout, or a bridge that can't
  reach the server) is tried again on the same model: `Kernel:ModelRetries` more times (2),
  after `Kernel:ModelRetryDelaySeconds` (2, doubling) or the provider's `retry-after`.
- **A rate limit** (429) pauses that model for the provider's `retry-after` (30 s when it
  sends none, at most `Kernel:MaxRetryAfterSeconds`). The run moves straight to the next
  model. It waits only when there is no other model to move to.
- **Out of credit or quota** and **a refused key or model id** (401, 403, 404) hold the model
  out for `Kernel:ModelCooldownMinutes` (5).
- **A content filter** block moves on for that call only.
- **Anything else**, such as a prompt that is too long, fails the run, since every model would
  fail it the same way.

Pauses and cooldowns are shared by every session. The SDKs don't retry on their own. A
stream that fails part-way is tried again, and only a complete answer is stored.

Compaction's summary call is retried and handed to a fallback in the same way. A model that stands
in for a summary shows in the log, the traces and the usage records, not in the chat.

`Fallbacks` lists, in order, the aliases that answer when a model can't. Each fallback is a
full alias of its own, in both the Host and the bridge. This is the chain RockBot v1 used for
its Balanced tier:

```jsonc
// Host (appsettings or Models__* environment variables; no keys)
"Models": {
  "strong": { "Provider": "Anthropic", "ModelId": "claude-sonnet-5-6", "Fallbacks": ["strong-openrouter", "terra"], ... },
  "strong-openrouter": { "Provider": "Anthropic", "ModelId": "anthropic/claude-sonnet-5.6", ... },
  "terra": { "Provider": "OpenAICompatible", "ModelId": "gpt-5.6-terra", "Images": true, "Pdfs": true, ... }
}
// Bridge (keys live only here)
"Bridge": { "Models": {
  "strong": { "Provider": "Anthropic", "ApiKey": "..." },
  "strong-openrouter": { "Provider": "Anthropic", "Endpoint": "https://openrouter.ai/api", "ApiKey": "..." },
  "terra": { "Provider": "OpenAICompatible", "Endpoint": "https://<resource>.cognitiveservices.azure.com/openai/v1", "ApiKey": "..." }
} }
```

OpenRouter's Messages API keeps Anthropic prompt caching. The bridge sends it the key as a
bearer token, which is what OpenRouter expects. A fallback's own `Fallbacks` are not
followed. The kernel skips a fallback when the daily spend cap stops it (caps apply to the
model that actually runs), when its context window can't hold the prompt, or when it can't
be shown a file the first model was shown. Each call's usage is recorded under the name of the model that
answered, along with the model it stood in for. `rockbot usage` and the web UI's usage
tab show those calls and what they cost. A run's outcome, and the `rockbot.model_fallback`
AG-UI event, say when a fallback answered.

Claude 5 models tie their earlier thinking to the exact conversation that produced it, and Sonnet
5.6 refuses a request where something before it changed. RockBot's prompt does change (the date,
your memory, a compacted history), so it asks Anthropic to drop the thinking that no longer
matches. Through OpenRouter it sends no earlier thinking.

## Images and PDFs

`Images` and `Pdfs` say what a model can be shown. The default is yes on Anthropic and no on an
OpenAI-compatible endpoint; set `Pdfs` there only when the server takes PDF file parts.

The model looks at a PDF with its `read` tool, all of it or some pages (`pages`: `12-20`). It can look
at as many pages in one step as fit in a quarter of its `ContextWindowTokens`, at 2,000 tokens a page, and
never more than 100: 25 pages for a 200,000-token window. For a longer PDF, `read` answers with the
page count and asks for a range.

## Decision model

`rb decide` asks a cheap decision model (Microsoft-Decision-1 on Microsoft Foundry, about $0.042
per million input tokens, output free) a bounded question about some text, for scripts that triage
many items and for schedule gates:

```bash
rb mcp call mail list_unread '{}' | rb decide "Is any of this mail from a person and needs a reply?" yes no
rb decide "Which team should take this?" support billing sales < ticket.txt
```

It prints the label and its confidence (0 to 1). Two labels are a yes/no question, the first
meaning yes: it exits 10 (a gate's skip) when the answer is the second label with at least
`--min-confidence` (0.9), and 0 otherwise. When the model can't answer (not configured, failed,
too much text) it prints `unsure 0`, gives the reason on stderr and exits 0, so the work goes on.

A watch can use it too: a [condition](mcp-servers/watches.md#conditions-told-only-when-it-matters) lets a change wake the session only when it matters. The bridge holds the key and asks the model; the sandbox only has its `rb` token. Each call's
usage is recorded under the alias `decide`, in `rockbot usage` and the day's spend, but the daily
spend cap doesn't stop decisions: they are what lets a gate skip a run. In the bridge's settings:

```jsonc
"Bridge": { "Decision": {
  "Endpoint": "https://<resource>.services.ai.azure.com",
  "Deployment": "decision-1",
  "ApiKey": "...",
  // optional: "Path" ("/providers/microsoft/v1/systemone"), "TimeoutSeconds" (10),
  // "InputPricePerMillion" (0.042), "MaxStateChars" (100000)
} }
```

## Conversation titles

An untitled conversation gets its title from your first message, with one small call to the
conversation's own model beside the reply. If there is no topic yet ("hi"), or the call fails, your
next message tries again, up to three times. A schedule's session is named from its prompt the same
way. A title you type is never replaced; clear it, and your next message gets a new automatic one.

The call is recorded in `rockbot usage`, counts toward the day's spend, and isn't made on a priced
model once the daily cap is reached. Turn titles off with `Kernel:AutoTitles` (`true`) in the Host's settings.

## Long conversations

A long conversation is kept inside the model's context window by summarizing its older messages:
`Kernel:CompactAtFraction` (0.6) compacts a session once its prompt is estimated past that fraction
of the model's context window. The Main conversation can be summarized
earlier with `Kernel:MainCompactAtTokens` (0, the same limit as every conversation). A chat used now
and then sends its whole history again uncached, so a lower limit costs less per message, but it
summarizes more often, and each summary is made from the one before, so old detail fades sooner.
Set it well above the size of the fixed prompt (rules, memory, skills): a limit that prompt has outgrown is
ignored, and the usual one applies. The full text stays in the session's `sessions/<id>.jsonl` history.

## Background runs

A background run (`spawn`) or a schedule fire gets its own session. A run that finds no slot
free is queued and starts when one frees — a schedule fire is never refused, it just waits.
In the Host's `Kernel` settings:

- `Kernel:MaxConcurrentBackgroundRuns` (3; 0 or less: no limit): background turns running at once.
- `Kernel:MaxConcurrentRunsPerModel` (none; e.g. `{ "local": 2 }`): an extra cap for one model alias.
- `Kernel:MaxWaitingBackgroundRuns` (10; 0 or less: no limit): turns waiting before `spawn` refuses.

The session that started a run can keep controlling it: the `runs` tool lists the runs that session
started and what each is doing, sends one a message — more instructions, or a follow-up question
after it finished — and stops one, with every run below it. A stop is noted in the run's history.
When the user made it, the session that started the run hears of it. In the web UI, the Operations
panel lists every run, whoever started it, and lets the user stop one.

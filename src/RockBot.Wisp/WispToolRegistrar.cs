using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Wisp;

/// <summary>
/// Hosted service that registers the <c>spawn_wisps</c> tool with the tool registry.
/// </summary>
internal sealed class WispToolRegistrar(
    IToolRegistry registry,
    WispExecutor wispExecutor,
    IWorkingMemory workingMemory,
    WispOptions options,
    ILoggerFactory loggerFactory,
    ILogger<WispToolRegistrar> logger,
    WispDispatchCircuitBreaker circuitBreaker,
    IWispExecutionLog? executionLog = null,
    IFeedbackStore? feedbackStore = null,
    ISkillStore? skillStore = null,
    ISkillUsageStore? skillUsageStore = null,
    IMcpToolDirectory? mcpToolDirectory = null,
    WispActivityReporter? activity = null) : IHostedService
{
    internal const string SpawnWispsSchema = """
        {
          "type": "object",
          "properties": {
            "definitions": {
              "type": "array",
              "description": "One or more wisp pipeline definitions to execute. Multiple definitions run concurrently. Each is either a full definition (description + steps) or a saved wisp by reference (wisp + inputs).",
              "minItems": 1,
              "items": {
                "type": "object",
                "properties": {
                  "wisp": {
                    "type": "string",
                    "description": "Run a saved wisp instead of sending steps: \"<skill>/<resource file>\", e.g. \"mail/unread.json\". Give only 'inputs' to change, and optionally 'description'."
                  },
                  "description": {
                    "type": "string",
                    "description": "Human-readable description of what this pipeline does. Required unless 'wisp' is given."
                  },
                  "tools": {
                    "type": "array",
                    "items": { "type": "string" },
                    "description": "Optional additional tools for LLM steps: a tool name (e.g. web_browse), a typed MCP tool name (server__tool), or an MCP server name for all of that server's typed tools. LLM steps already get the typed tools the Direct steps call."
                  },
                  "inputs": {
                    "type": "object",
                    "description": "Optional named values for this run, read in steps as {{inputs.<name>}} or {{inputs.<name>.<field>}}. Values are literal."
                  },
                  "retry_of": {
                    "type": "string",
                    "description": "Optional: the id of the wisp run this one retries (\"wisp-0123abc\", as the earlier run's result reported it). The run is then shown as a retry of it — linked in the activity panel and run history — instead of standing as an unrelated run. Only for re-running work that already ran; leave it off for new work."
                  },
                  "steps": {
                    "type": "array",
                    "description": "Ordered steps to execute. Steps run in order, one at a time, except that consecutive steps with the same 'parallel' name run at the same time. Required unless 'wisp' is given.",
                    "minItems": 1,
                    "items": {
                      "type": "object",
                      "properties": {
                        "id": { "type": "string", "description": "Unique step identifier." },
                        "mode": { "type": "string", "enum": ["Direct", "Llm", "Set"], "description": "Direct = harness calls tool (zero LLM tokens). Llm = lightweight LLM interprets prompt. Set = harness computes 'value' from earlier steps (no tool, zero LLM tokens)." },
                        "value": { "description": "mode=Set only: the value to compute, read later as {{steps.<id>.result}}. A literal (strings may hold templates; objects and arrays are built member by member), or one operator: {\"count\": list}, {\"first\": list}, {\"coalesce\": [a, b, ...]}, or any 'when' operator." },
                        "gateway": { "type": "string", "enum": ["Mcp", "A2A", "Script", "Web"], "description": "Tool backend for Direct steps." },
                        "server": { "type": "string", "description": "MCP server name (gateway=Mcp). Optional when 'tool' is a typed name." },
                        "tool": { "type": "string", "description": "gateway=Mcp: the typed tool name as it appears in your tool list (server__tool), or the server's own tool name together with 'server'. gateway=Web: the web tool name." },
                        "params": { "type": "object", "description": "Tool parameters as key-value pairs." },
                        "prompt": { "type": "string", "description": "Prompt for LLM steps (mode=Llm). Must be self-contained." },
                        "agent": { "type": "string", "description": "A2A agent name (gateway=A2A)." },
                        "skill": { "type": "string", "description": "A2A skill ID (gateway=A2A)." },
                        "message": { "type": "string", "description": "A2A message content (gateway=A2A)." },
                        "metadata": { "type": "object", "description": "Optional A2A message metadata (gateway=A2A): per-skill control parameters the target agent advertises in its skill description (e.g. providerId, count, since). Values must be primitives (string/number/boolean) and may hold {{steps.<id>.result.<path>}} or, with for_each, {{item.<field>}} templates. Use this for filter/control hints, not the message text." },
                        "timeout_minutes": { "type": "integer", "description": "How long an A2A step waits for the agent's answer, in minutes (gateway=A2A, default 5). The answer is the step's result." },
                        "input_from": { "type": "string", "description": "File path or {{steps.id.result}} template for step input." },
                        "output_to": { "type": "string", "description": "File path to write step output." },
                        "on_failure": {
                          "type": "object",
                          "properties": {
                            "action": { "type": "string", "enum": ["abort", "skip_to"] },
                            "skip_to": { "type": "string", "description": "Step ID to jump to on failure." }
                          }
                        },
                        "when": { "type": "object", "description": "Optional guard: the step runs only if this condition is true, else it is skipped. One operator per object: eq, ne, gt, gte, lt, lte, in, contains ([a, b]); exists, empty (one operand); ran (an earlier step id); and, or ([conditions]); not (condition). Operands are literals or templates. On a for_each step, a condition that reads {{item...}} filters the elements." },
                        "parallel": { "type": "string", "description": "A group name. Two or more consecutive steps with the same name run at the same time; the next step starts when all have finished and can read every member's result. A member can't read another member of its group, and can't use for_each or on_failure." },
                        "save_as": { "type": "string", "description": "Save this step's output to working memory under a full key, e.g. \"shared/mail/unread\", so it outlives the wisp." },
                        "save_ttl_minutes": { "type": "integer", "minimum": 1, "description": "save_as only: how long the entry is kept (default 60)." },
                        "for_each": { "type": "string", "description": "Direct steps only. Run this step once per element of a JSON array from an earlier step: a single {{steps.<id>.result}} or {{steps.<id>.result.<path>}} template that resolves to an array. Reference the element in params (or an A2A step's message and metadata) as {{item}} / {{item.<field>}}, its position as {{item_index}}. Zero LLM tokens. Result: a JSON array in input order of {index, ok, result} or {index, ok:false, error}." },
                        "carry": { "description": "for_each only: keep each source element in its result entry as \"source\", so a later for_each over this step's result can read it. true keeps the whole element; a list of field names keeps those." },
                        "as": { "type": "string", "description": "for_each only: an alias for {{item}}, e.g. \"msg\" for {{msg.id}}." },
                        "max_items": { "type": "integer", "minimum": 1, "description": "for_each only: most elements allowed (default 25, ceiling 100). A longer list fails the step before any element runs." },
                        "concurrency": { "type": "integer", "minimum": 1, "description": "for_each only: elements run at once (default 1, maximum 4)." },
                        "on_item_failure": { "type": "string", "enum": ["abort", "continue"], "description": "for_each only: abort (default) stops at the first failed element and fails the step; continue runs the rest and succeeds if any element succeeded." }
                      },
                      "required": ["id", "mode"]
                    }
                  }
                }
              }
            }
          },
          "required": ["definitions"]
        }
        """;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registry.Register(new ToolRegistration
        {
            Name = "spawn_wisps",
            Description = """
                Execute one or more lightweight wisp pipelines. Multiple wisps run concurrently
                (up to the configured limit). Each wisp is a harness-supervised pipeline where
                you provide explicit step-by-step instructions. Direct steps invoke tools with
                zero LLM tokens. LLM steps use minimal context. Much cheaper than subagents for
                procedural tasks. Returns a batch result with per-wisp success/failure and writes
                a summary to working memory.

                MCP steps name the tool by its typed name (server__tool) and pass that tool's own
                arguments in params. If the typed tool is in your tool list, its schema is already
                in context; otherwise call mcp_get_service_details(server_name=...) once so you
                have the exact parameter schema for each tool. Authoring from training priors is where wisps
                most often go wrong — parameter names (e.g. `timeMin` vs `startDate`) vary by
                server and cannot be guessed reliably.

                Reuse before authoring: if a skill you've loaded has a Wisp resource listed in
                its manifest, run it by reference rather than composing from scratch:
                `{ "wisp": "<skill>/<resource file>", "inputs": { ... } }`, giving only the inputs
                you want to change. To change its steps, fetch it with get_skill_resource and send
                the full definition. Conversely, once a wisp you authored works and the task
                could come up again, save it as a Wisp resource on the relevant skill
                (promote_skill_asset) so future
                sessions run it by reference. Save it whether or not it needed debugging, with
                its run-specific values in `inputs`.

                Prefer one wisp to a series of your own tool calls whenever you know the calls
                up front, including one call per item of a list (for_each) and steps chosen by
                a result (when).

                Re-running work that already ran? Give the earlier run's id as `retry_of` on its
                definition so the history shows the retry linked to the run it retries, rather
                than as another unrelated run.

                Template references between steps:
                - `{{steps.<id>.result}}` — the entire raw output of step <id>
                - `{{steps.<id>.result.a.b.c}}` — extracts field `a.b.c` from step <id>'s
                  output parsed as JSON. Object-property navigation only (no array index).
                  Only valid when the upstream step produced a JSON object.
                - `{{steps.<id>.output_to}}` — the file path that step wrote to.
                If a template can't be resolved it is left literal in the params and the
                tool call will fail — check your path against the upstream step's output.

                Beyond plain steps (details and examples in get_tool_guide("wisp")):
                - Inputs: a top-level `"inputs": { ... }`, read as `{{inputs.<name>}}`. A missing
                  input fails the wisp before any step runs.
                - Conditions: `"when": { "eq": ["{{steps.<id>.result.<field>}}", "x"] }` on a step
                  skips it when false. One that can't be evaluated fails the step.
                - Derived values: a `"mode": "Set"` step with a `"value"` computes a count, a
                  first element, a default or a test for later steps, with no tool call.
                - Working memory: `"save_as": "shared/<path>"` on a step keeps its output past the
                  wisp; an input of `{ "from_wm": "<key>" }` reads an entry in.
                - Parallel steps: give consecutive independent steps the same `"parallel": "<group>"`
                  and they run at the same time; the step after them reads all their results.

                Fan-out: a Direct step with `"for_each": "{{steps.<id>.result.<path>}}"` runs once
                per element of that array, with zero LLM tokens. Its params use `{{item}}`,
                `{{item.<field>}}` and `{{item_index}}`. Use for_each when the list comes from an
                earlier step; put independent work you already know in separate definitions of
                one batch instead. See get_tool_guide("wisp") for limits and the result shape.
                """,
            ParametersSchema = SpawnWispsSchema,
            Source = "wisp"
        }, new SpawnWispsExecutor(wispExecutor, executionLog, feedbackStore, workingMemory, options,
            loggerFactory.CreateLogger<SpawnWispsExecutor>(), circuitBreaker, skillStore, skillUsageStore,
            mcpToolDirectory, activity));
        logger.LogInformation("Registered tool: spawn_wisps");

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

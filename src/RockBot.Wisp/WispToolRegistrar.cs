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
    IMcpToolDirectory? mcpToolDirectory = null) : IHostedService
{
    private const string SpawnWispsSchema = """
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
                    "description": "Run a saved wisp instead of sending steps: \"<skill>/<resource file>\" of a skill's Wisp resource, e.g. \"mail/unread.json\". Give only 'inputs' (values to change from the saved ones) and optionally 'description' with it."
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
                    "description": "Optional named values for this run, referenced from steps as {{inputs.<name>}} or {{inputs.<name>.<field>}}. Keep the values that change between runs here, so a saved wisp is reused by changing inputs only. Values are literal (no templates inside them)."
                  },
                  "steps": {
                    "type": "array",
                    "description": "Ordered steps to execute. Each step runs sequentially within this wisp. Required unless 'wisp' is given.",
                    "minItems": 1,
                    "items": {
                      "type": "object",
                      "properties": {
                        "id": { "type": "string", "description": "Unique step identifier." },
                        "mode": { "type": "string", "enum": ["Direct", "Llm", "Set"], "description": "Direct = harness calls tool (zero LLM tokens). Llm = lightweight LLM interprets prompt. Set = harness computes 'value' from earlier steps (no tool, zero LLM tokens)." },
                        "value": { "description": "mode=Set only: the value this step computes, read later as {{steps.<id>.result}}. A literal (strings may hold templates; a string that is exactly one template keeps that value's type; objects and arrays are built member by member), or one operator: {\"coalesce\": [a, b, ...]} first that resolves and isn't null; {\"count\": list}; {\"first\": list}; or any 'when' operator, giving true or false." },
                        "gateway": { "type": "string", "enum": ["Mcp", "A2A", "Script", "Web"], "description": "Tool backend for Direct steps." },
                        "server": { "type": "string", "description": "MCP server name (gateway=Mcp). Optional when 'tool' is a typed name." },
                        "tool": { "type": "string", "description": "gateway=Mcp: the typed tool name as it appears in your tool list (server__tool), or the server's own tool name together with 'server'. gateway=Web: the web tool name." },
                        "params": { "type": "object", "description": "Tool parameters as key-value pairs." },
                        "prompt": { "type": "string", "description": "Prompt for LLM steps (mode=Llm). Must be self-contained." },
                        "agent": { "type": "string", "description": "A2A agent name (gateway=A2A)." },
                        "skill": { "type": "string", "description": "A2A skill ID (gateway=A2A)." },
                        "message": { "type": "string", "description": "A2A message content (gateway=A2A)." },
                        "metadata": { "type": "object", "description": "Optional A2A message metadata (gateway=A2A): per-skill control parameters the target agent advertises in its skill description (e.g. providerId, count, since). Values must be primitives (string/number/boolean). Use this for filter/control hints, not the message text." },
                        "timeout_minutes": { "type": "integer", "description": "A2A task timeout in minutes (gateway=A2A, default 5)." },
                        "input_from": { "type": "string", "description": "File path or {{steps.id.result}} template for step input." },
                        "output_to": { "type": "string", "description": "File path to write step output." },
                        "on_failure": {
                          "type": "object",
                          "properties": {
                            "action": { "type": "string", "enum": ["abort", "skip_to"] },
                            "skip_to": { "type": "string", "description": "Step ID to jump to on failure." }
                          }
                        },
                        "when": { "type": "object", "description": "Optional guard: the step runs only if this condition is true; otherwise it is skipped and reported as skipped. One operator per object: eq, ne, gt, gte, lt, lte ([a, b]); in ([value, list]); contains ([text or list, value]); exists, empty (one operand); ran (an earlier step id); and, or ([conditions]); not (condition). An operand is a literal or a template such as {{steps.<id>.result.<field>}}. Example: {\"eq\": [\"{{steps.check.result.status}}\", \"open\"]}. On a for_each step, a condition that reads {{item...}} filters the elements." },
                        "for_each": { "type": "string", "description": "Direct steps only, not A2A. Run this step once per element of a JSON array from an earlier step: a single {{steps.<id>.result}} or {{steps.<id>.result.<path>}} template that resolves to an array. Reference the element in params as {{item}} / {{item.<field>}}, its position as {{item_index}}. Zero LLM tokens. Result: a JSON array in input order of {index, ok, result} or {index, ok:false, error}." },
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
                the full definition. Conversely, once you've authored a wisp
                that works — especially after debugging through a failure — save it back as
                a Wisp resource on the relevant skill so future sessions can reuse it.

                Template references between steps:
                - `{{steps.<id>.result}}` — the entire raw output of step <id>
                - `{{steps.<id>.result.a.b.c}}` — extracts field `a.b.c` from step <id>'s
                  output parsed as JSON. Object-property navigation only (no array index).
                  Only valid when the upstream step produced a JSON object.
                - `{{steps.<id>.output_to}}` — the file path that step wrote to.
                If a template can't be resolved it is left literal in the params and the
                tool call will fail — check your path against the upstream step's output.

                Inputs: put the values that change between runs in a top-level
                `"inputs": { "account": "work", "max": 10 }` and reference them as `{{inputs.account}}`
                in params, message, prompt, input_from or output_to. A param that is exactly one
                reference keeps the input's JSON type. A reference to an input that isn't there
                fails the wisp before any step runs. A saved wisp run by reference accepts only
                the inputs it was saved with.

                Conditions: any step can carry `"when": { ... }`, a condition the harness checks
                with zero LLM tokens; false skips the step. if/else is two steps with opposite
                conditions; a switch is one step per case. A step that uses the result of a
                skipped step must be guarded too (`{ "ran": "<id>" }`). A condition that can't be
                evaluated fails the step; it is never treated as false. See get_tool_guide("wisp").

                Derived values: a step with `"mode": "Set"` and a `"value"` computes something
                once, with no tool call, for later steps to read as `{{steps.<id>.result}}`: a
                count, the first of a list, a default (`coalesce`), a true/false test, or an object
                gathered from several steps. Compute the value a switch tests once, then guard
                each case on it.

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
            mcpToolDirectory));
        logger.LogInformation("Registered tool: spawn_wisps");

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

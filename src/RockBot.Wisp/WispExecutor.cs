using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Memory;
using RockBot.Tools;

namespace RockBot.Wisp;

/// <summary>
/// Executes a <see cref="WispDefinition"/> — a harness-native pipeline with optional LLM steps.
/// Direct steps invoke tools with zero LLM tokens; LLM steps use a minimal context with
/// restricted tool scope.
/// </summary>
internal sealed class WispExecutor(
    IToolRegistry toolRegistry,
    IWorkingMemory workingMemory,
    AgentLoopRunner agentLoopRunner,
    WispOptions options,
    ILogger<WispExecutor> logger,
    ILlmClient? llmClient = null,
    ISessionA2ACanceller? a2aCanceller = null,
    IMcpPreflightRecovery? preflightRecovery = null,
    IMcpToolDirectory? mcpToolDirectory = null,
    ISessionWorkRegistry? sessionWorkRegistry = null,
    ToolEffectClassifier? toolEffects = null)
{
    private const int DefaultLlmStepMaxIterations = 10;

    /// <summary>What counts as a change (#884), following MCP tool annotations where the host has them.</summary>
    internal ToolEffectClassifier ToolEffects { get; } = toolEffects ?? ToolEffectClassifier.Heuristic;
    private const int MaxNestedArgumentChars = 300;
    private const int InputChunkingThreshold = 8_000;
    private const int ChunkMaxLength = 20_000;
    private const string NoCorrectionSentinel = "NO_CORRECTION";
    private static readonly TimeSpan WispChunkTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan McpReadinessPollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The MCP management tool names. These are registered as a single batch by
    /// <c>McpServersIndexedHandler.RegisterManagementTools</c> on the first
    /// <c>McpServersIndexed</c> message, so the presence of any one implies all are
    /// present. Their absence in the tool registry is a transient startup/reconnect
    /// readiness condition rather than a wisp-authoring (Structural) bug.
    /// Keep this list in sync with <c>McpServersIndexedHandler.RegisterManagementTools</c>
    /// (the csproj boundary prevents sharing a single constant).
    /// </summary>
    private static readonly HashSet<string> McpManagementToolNames = new(StringComparer.Ordinal)
    {
        "mcp_list_services",
        "mcp_get_service_details",
        "mcp_invoke_tool",
        "mcp_register_server",
        "mcp_unregister_server",
        "mcp_get_prompt",
        "mcp_list_resources",
        "mcp_read_resource",
    };

    internal static readonly string WispDirectives =
        """
        You are a wisp — a lightweight execution step in a larger pipeline.
        Execute the task described in the user message using only the tools provided.
        Rules:
        - Call only the tools listed in your tool set
        - Do not improvise additional steps beyond what is asked
        - Report the result of your work concisely
        - If a tool call fails, stop and return the error
        - Use working memory to store intermediate results when instructed
        """;

    /// <summary>
    /// Executes the steps in the wisp definition in order, returning a structured result. The
    /// members of a <c>parallel</c> group (#901) run at the same time.
    /// </summary>
    /// <param name="parentSessionId">Session id of the agent that spawned this wisp.
    /// Used as the <c>SessionId</c> on tool invocations so post-flight recovery enrichment
    /// (and the pre-flight recovery hook, when wired) can surface recent same-session
    /// tool calls. Falls back to <paramref name="wispId"/> when null — preserves
    /// pre-existing behaviour for tests and callers that don't track a parent session.</param>
    public Task<WispExecutionResult> ExecuteAsync(
        WispDefinition definition,
        string wispId,
        CancellationToken ct) =>
        ExecuteAsync(definition, wispId, parentSessionId: null, ct);

    /// <inheritdoc cref="ExecuteAsync(WispDefinition, string, CancellationToken)"/>
    /// <param name="inputRounds">
    /// The tally the run counts its InputRequired rounds into (#948). The caller may own it,
    /// to read the count when this run throws instead of returning; null creates one here.
    /// </param>
    public async Task<WispExecutionResult> ExecuteAsync(
        WispDefinition definition,
        string wispId,
        string? parentSessionId,
        CancellationToken ct,
        WispInputRoundTally? inputRounds = null)
    {
        logger.LogInformation("Wisp {WispId} starting: {Description} ({StepCount} steps)",
            wispId, definition.Description, definition.Steps.Count);

        // A wisp runs inside its parent's tool call and makes MCP calls under the parent's session,
        // but it has no mcp_answer: a server's question must get the server's responder, not be
        // handed back to a caller that can't answer it.
        using var noHandback = McpHandbackContext.Suppress();

        // Nor can it take a result in a later turn: a step needs its tool's result now.
        using var noBackgroundTasks = McpTaskContext.Suppress();

        // The A2A tasks this run dispatches, by id: they are tracked under the spawning session,
        // shared with the parent's own calls and sibling wisps, so an abort cancels these alone.
        using var a2aDispatches = A2ADispatchScope.Begin();

        // An agent call made by this run waits for the agent's answer and returns it, as any other
        // tool does (#912). A dispatch that returned at once left the step "done" with no result,
        // and the next agent call was refused while the first was still pending.
        using var inlineA2AResults = A2AInlineResultContext.Begin();
        var cancelledAgentTasks = 0;

        // #948: the InputRequired rounds this run's agents ask for, counted per execution —
        // whether or not the UI listens (#933).
        inputRounds ??= new WispInputRoundTally();

        var overallSw = Stopwatch.StartNew();
        var stepResults = new List<WispStepResult>();
        var resultsByStepId = new Dictionary<string, WispStepResult>(StringComparer.OrdinalIgnoreCase);
        var wispNamespace = $"wisp/{wispId}";
        var skipToStepId = (string?)null;

        // #899: everything that can be known to be wrong before a step runs is checked here, so a
        // wisp with such a mistake does no work at all. In order: inputs read from working memory
        // are fetched; every {{inputs...}} reference is filled; 'when', Set 'value', 'save_as' and
        // 'for_each' are checked. The result keeps the definition as authored.
        var authored = definition;
        var notStartedAt = 0;
        var (withMemoryInputs, notStarted) = await WispMemory.ResolveInputsAsync(definition, workingMemory);
        definition = withMemoryInputs;
        notStarted ??= WispInputs.TryExpand(definition, out definition, out notStartedAt);
        // #901: before the condition check, so a member reading a sibling hears about the group
        // rather than "not an earlier step".
        notStarted ??= WispParallel.Validate(definition, out notStartedAt);
        notStarted ??= WispCondition.Validate(definition, out notStartedAt);
        notStarted ??= WispValue.Validate(definition, out notStartedAt);
        notStarted ??= WispMemory.Validate(definition, options, out notStartedAt);

        // for_each mistakes are in the definition too. Found only when the step was reached, a
        // wrong template in the second stage of a chain would surface after the first stage had
        // made its call for every element.
        for (var s = 0; notStarted is null && s < definition.Steps.Count; s++)
        {
            notStarted = ForEachStepValidator.Validate(definition.Steps[s], s, definition);
            notStartedAt = s;
        }
        if (notStarted is not null)
        {
            logger.LogWarning("Wisp {WispId} not started: {Error}", wispId, notStarted.Message);
            return new WispExecutionResult
            {
                WispId = wispId,
                IsSuccess = false,
                StepResults =
                [
                    new WispStepResult
                    {
                        StepId = notStartedAt < authored.Steps.Count ? authored.Steps[notStartedAt].Id : WispInputs.Name,
                        StepIndex = notStartedAt,
                        IsSuccess = false,
                        Error = notStarted,
                        Duration = TimeSpan.Zero
                    }
                ],
                Duration = overallSw.Elapsed,
                Definition = authored
            };
        }

        // #665: files a wisp writes or uploads count toward the conversation that spawned it.
        if (!string.IsNullOrEmpty(parentSessionId))
        {
            sessionWorkRegistry?.LinkSession(wispId, parentSessionId);
            sessionWorkRegistry?.LinkSession(wispNamespace, parentSessionId);
        }

        // #901: parallel groups, by the position of their first step.
        var groupsByStart = WispParallel.Groups(definition).ToDictionary(g => g.Start);

        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];

            // #901: a parallel group runs as one unit, and the step after it starts when every
            // member has finished.
            if (groupsByStart.TryGetValue(i, out var group))
            {
                // A skip_to can only target a group's first step (checked before the run), so a
                // group is either jumped over whole or resumed at.
                if (skipToStepId is not null && !string.Equals(step.Id, skipToStepId, StringComparison.OrdinalIgnoreCase))
                {
                    for (var m = group.Start; m < group.End; m++)
                    {
                        var skippedMember = SkippedByOnFailure(definition.Steps[m], m);
                        stepResults.Add(skippedMember);
                        resultsByStepId[skippedMember.StepId] = skippedMember;
                        WispRunContext.Current?.StepSkipped(m);
                    }
                    i = group.End - 1;
                    continue;
                }
                skipToStepId = null;

                // Members read only steps before the group, so resultsByStepId is not written
                // until every member has finished and needs no copy.
                var memberResults = await RunGroupAsync(group, definition, wispId, parentSessionId, wispNamespace,
                    resultsByStepId, inputRounds, ct);
                foreach (var memberResult in memberResults)
                {
                    stepResults.Add(memberResult);
                    resultsByStepId[memberResult.StepId] = memberResult;
                }
                i = group.End - 1;

                // Members have no on_failure (checked before the run): a failed member fails the
                // wisp. The first failure in definition order is the one reported.
                if (memberResults.FirstOrDefault(r => !r.IsSuccess) is { } failedMember)
                {
                    logger.LogWarning("Wisp {WispId} aborting at step {StepId} in parallel group {Group}: {Error}",
                        wispId, failedMember.StepId, group.Name, failedMember.Error?.Message);
                    cancelledAgentTasks = await CancelA2AOnAbortAsync(wispId, failedMember.StepId, a2aDispatches.TaskIds);
                    break;
                }

                logger.LogInformation("Wisp {WispId} parallel group {Group} completed ({Count} steps)",
                    wispId, group.Name, group.Count);
                continue;
            }

            // Handle skip_to from a prior step's on_failure
            if (skipToStepId is not null)
            {
                if (!string.Equals(step.Id, skipToStepId, StringComparison.OrdinalIgnoreCase))
                {
                    var skippedResult = SkippedByOnFailure(step, i);
                    stepResults.Add(skippedResult);
                    resultsByStepId[step.Id] = skippedResult;
                    WispRunContext.Current?.StepSkipped(i);
                    continue;
                }
                skipToStepId = null; // Reached the target step, resume normal execution
            }

            var stepResult = await RunStepAsync(step, i, definition, wispId, parentSessionId, wispNamespace,
                resultsByStepId, inputRounds, llmSessionId: null, ct);

            stepResults.Add(stepResult);
            resultsByStepId[step.Id] = stepResult;

            if (stepResult.WasSkipped)
                continue;

            if (!stepResult.IsSuccess)
            {
                // Handle on_failure branching for direct steps
                if (step.Mode == StepMode.Direct && step.OnFailure is not null)
                {
                    if (string.Equals(step.OnFailure.Action, "skip_to", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(step.OnFailure.SkipTo))
                    {
                        logger.LogInformation("Wisp {WispId} step {StepId} failed, skipping to {SkipTo}",
                            wispId, step.Id, step.OnFailure.SkipTo);
                        // Mark the failure as handled so it doesn't count against overall success
                        stepResults[^1] = stepResult with { FailureHandled = true };
                        resultsByStepId[step.Id] = stepResults[^1];
                        skipToStepId = step.OnFailure.SkipTo;
                        continue;
                    }
                }

                // Default: abort on failure.
                logger.LogWarning("Wisp {WispId} aborting at step {StepId}: {Error}",
                    wispId, step.Id, stepResult.Error?.Message);
                cancelledAgentTasks = await CancelA2AOnAbortAsync(wispId, step.Id, a2aDispatches.TaskIds);
                break;
            }

            logger.LogInformation("Wisp {WispId} step {StepId} completed in {Duration:F1}ms",
                wispId, step.Id, stepResult.Duration.TotalMilliseconds);
        }

        overallSw.Stop();
        var isSuccess = stepResults.All(s => s.IsSuccess || s.WasSkipped || s.FailureHandled);

        // On success, shorten TTL so results stay available for the calling agent to inspect or
        // hand to a worker (input_keys, #847), then expire naturally. On failure, keep full TTL
        // for debugging.
        if (isSuccess)
        {
            var successTtl = SuccessTtl;
            var entries = await workingMemory.ListAsync(wispNamespace);
            foreach (var entry in entries)
            {
                await workingMemory.SetAsync(entry.Key, entry.Value,
                    ttl: successTtl, category: entry.Category, tags: entry.Tags);
            }
            logger.LogDebug("Wisp {WispId} set {Ttl} TTL on {Count} working memory entries in {Namespace}",
                wispId, successTtl, entries.Count, wispNamespace);
        }

        logger.LogInformation("Wisp {WispId} finished: success={Success}, duration={Duration:F1}ms",
            wispId, isSuccess, overallSw.Elapsed.TotalMilliseconds);

        return new WispExecutionResult
        {
            WispId = wispId,
            IsSuccess = isSuccess,
            StepResults = stepResults,
            Duration = overallSw.Elapsed,
            Definition = authored,
            CancelledAgentTasks = cancelledAgentTasks,
            // #948: the distinct rounds this run's agents asked for, counted per execution.
            InputRounds = inputRounds.Count
        };
    }

    private static WispStepResult SkippedByOnFailure(WispStep step, int index) => new()
    {
        StepId = step.Id,
        StepIndex = index,
        IsSuccess = true,
        WasSkipped = true,
        SkipReason = WispCondition.SkippedByOnFailure,
        Duration = TimeSpan.Zero
    };

    /// <summary>
    /// Cancels the in-flight A2A tasks this wisp dispatched when it aborts, so the remote agent
    /// doesn't keep running work whose result has nowhere to go — the LLM's wisp retry would
    /// otherwise cause duplicate remote execution. Returns how many it cancelled, which the wisp's
    /// result reports: a cancelled call is not a call that failed.
    /// </summary>
    /// <remarks>
    /// Runs on its own short timeout rather than the wisp's token: an abort is often caused by
    /// that token being cancelled, and the remote tasks still need cancelling then. Never throws,
    /// so the wisp's result is always returned.
    /// <para>
    /// Tasks are cancelled by the ids this run recorded (<see cref="A2ADispatchScope"/>), not by
    /// session: <c>invoke_agent</c> tracks them under the spawning session, which also holds the
    /// parent's own tasks and sibling wisps'. Ids whose results already arrived are passed over.
    /// </para>
    /// </remarks>
    private async Task<int> CancelA2AOnAbortAsync(string wispId, string stepId, IReadOnlyList<string> dispatchedTaskIds)
    {
        if (a2aCanceller is null || dispatchedTaskIds.Count == 0)
            return 0;
        using var timeout = new CancellationTokenSource(A2ACancelOnAbortTimeout);
        try
        {
            var cancelled = await a2aCanceller.CancelTasksAsync(
                dispatchedTaskIds, $"wisp {wispId} aborted at step '{stepId}'", timeout.Token);
            if (cancelled > 0)
            {
                logger.LogInformation(
                    "Wisp {WispId} cancelled {Count} in-flight A2A task(s) on abort",
                    wispId, cancelled);
            }
            return cancelled;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Wisp {WispId}: failure-driven A2A cancellation failed — continuing abort",
                wispId);
            return 0;
        }
    }

    private static readonly TimeSpan A2ACancelOnAbortTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Runs the members of a parallel group (#901) at the same time, at most
    /// <see cref="WispOptions.ParallelMaxConcurrency"/> at once, and returns their results in
    /// definition order. A member that fails doesn't cancel its siblings: each runs to the end.
    /// Cancellation stops new launches; a member that never started reports "Step was cancelled".
    /// </summary>
    private async Task<WispStepResult[]> RunGroupAsync(
        WispParallel.Group group,
        WispDefinition definition,
        string wispId,
        string? parentSessionId,
        string wispNamespace,
        IReadOnlyDictionary<string, WispStepResult> prior,
        WispInputRoundTally inputRounds,
        CancellationToken ct)
    {
        var concurrency = Math.Max(1, options.ParallelMaxConcurrency);
        logger.LogInformation("Wisp {WispId} parallel group {Group}: steps {First}-{Last} of {StepCount}, up to {Concurrency} at once",
            wispId, group.Name, group.Start + 1, group.End, definition.Steps.Count, concurrency);

        var results = new WispStepResult?[group.Count];
        using var slots = new SemaphoreSlim(concurrency);
        var running = new List<Task>(group.Count);
        try
        {
            for (var m = 0; m < group.Count; m++)
            {
                await slots.WaitAsync(ct);
                running.Add(RunMemberAsync(m));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stop launching; members already running finish below.
        }
        finally
        {
            // They use the semaphore disposed when this method returns. RunMemberAsync catches everything.
            await Task.WhenAll(running);
        }

        var ordered = new WispStepResult[group.Count];
        for (var m = 0; m < group.Count; m++)
        {
            var index = group.Start + m;
            ordered[m] = results[m] ?? new WispStepResult
            {
                StepId = definition.Steps[index].Id,
                StepIndex = index,
                IsSuccess = false,
                Error = new WispStepError { Category = FailureCategory.External, Message = "Step was cancelled" },
                Duration = TimeSpan.Zero
            };
        }
        return ordered;

        async Task RunMemberAsync(int m)
        {
            var index = group.Start + m;
            var step = definition.Steps[index];
            try
            {
                // Each LLM member runs its loop under its own session, so concurrent loops don't
                // share stash keys, typed-tool activations or fetch-registry origin.
                string? llmSessionId = null;
                if (step.Mode == StepMode.Llm)
                {
                    llmSessionId = $"{wispId}/{step.Id}";
                    if (!string.IsNullOrEmpty(parentSessionId))
                        sessionWorkRegistry?.LinkSession(llmSessionId, parentSessionId);
                }
                results[m] = await RunStepAsync(step, index, definition, wispId, parentSessionId, wispNamespace,
                    prior, inputRounds, llmSessionId, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Wisp {WispId} step {StepId} threw unexpected exception", wispId, step.Id);
                results[m] = new WispStepResult
                {
                    StepId = step.Id,
                    StepIndex = index,
                    IsSuccess = false,
                    Error = new WispStepError
                    {
                        Category = FailureCategory.External,
                        Message = ex is OperationCanceledException ? "Step was cancelled" : ex.Message
                    },
                    Duration = TimeSpan.Zero
                };
            }
            finally
            {
                slots.Release();
            }
        }
    }

    /// <summary>
    /// Runs one step: its <c>when</c> guard, its work and its <c>save_as</c>. A step whose guard
    /// is false comes back skipped. Never throws for a step's own failure.
    /// </summary>
    /// <param name="prior">Results of the steps this one may read. Only read, never written.</param>
    /// <param name="inputRounds">Counts the InputRequired rounds this step's agent calls ask
    /// for (#948), for the execution's result.</param>
    /// <param name="llmSessionId">Session id an LLM step's loop runs under; null for
    /// <paramref name="wispId"/>.</param>
    private async Task<WispStepResult> RunStepAsync(
        WispStep step,
        int index,
        WispDefinition definition,
        string wispId,
        string? parentSessionId,
        string wispNamespace,
        IReadOnlyDictionary<string, WispStepResult> prior,
        WispInputRoundTally inputRounds,
        string? llmSessionId,
        CancellationToken ct)
    {
        // #899: a step-level guard. One that reads the for_each element is evaluated per
        // element instead, inside the step. An operand that doesn't resolve fails the step:
        // it is never taken as false, which would skip the step's work unnoticed.
        WispStepError? guardError = null;
        if (step.When is { } when)
        {
            // A guard that reads the element can still be false for every element (its source
            // step didn't run, say): then the step is skipped like any other.
            var readsElement = step.IsIterated && WispCondition.ReadsElement(when, step.As);
            string? whenProblem = null;
            bool? verdict = readsElement
                ? (WispCondition.IsFalseForEveryElement(when, prior, step.As) ? false : true)
                : WispCondition.Evaluate(when, prior, item: null, out whenProblem);
            if (verdict == false)
            {
                logger.LogInformation("Wisp {WispId} step {StepId} skipped: its 'when' was false", wispId, step.Id);
                WispRunContext.Current?.StepSkipped(index);
                return new WispStepResult
                {
                    StepId = step.Id,
                    StepIndex = index,
                    IsSuccess = true,
                    WasSkipped = true,
                    SkipReason = WispCondition.SkippedByWhen,
                    Duration = TimeSpan.Zero
                };
            }
            if (verdict is null)
                guardError = new WispStepError
                {
                    Category = FailureCategory.Data,
                    Message = $"Step '{step.Id}' could not evaluate its 'when': {whenProblem}"
                };
        }

        // A step that runs must not read the result of one its guard skipped.
        guardError ??= WispCondition.SkippedDependency(step, definition, prior);

        logger.LogInformation("Wisp {WispId} step {StepIndex}/{StepCount}: {StepId} (mode={Mode})",
            wispId, index + 1, definition.Steps.Count, step.Id, step.Mode);

        var stepSw = Stopwatch.StartNew();
        WispStepResult stepResult;
        // #933: the UI's card for this wisp shows the step running.
        WispRunContext.Current?.StepStarted(index, step);
        // #948: while the step runs, an A2A agent's input rounds are counted — always, whether
        // or not the UI listens — and shown on the step's card when there is a run to report to.
        // The run is captured now: a round may be answered on another flow later (the queue
        // transport answers from a subscriber's), where the wisp's own context is gone. The
        // scope flows into the step's tool loop and its for_each items; the innermost step's
        // handler receives.
        var uiReport = WispRunContext.Current is { } reported ? reported.A2AReportHandler(index, step) : null;
        using var a2aReport = A2AInputRequiredReport.Begin((taskId, agent, round, state, question) =>
        {
            inputRounds.Record(taskId, round, state);
            uiReport?.Invoke(taskId, agent, round, state, question);
        });

        try
        {
            // A guard that couldn't be evaluated, or a dependency on a skipped step. (for_each
            // itself was checked for every step before the first one ran: see the pre-flight.)
            if (guardError is { } forEachError)
            {
                stepResult = new WispStepResult
                {
                    StepId = step.Id,
                    StepIndex = index,
                    IsSuccess = false,
                    Error = forEachError,
                    Duration = stepSw.Elapsed
                };
            }
            else
            {
                stepResult = step.Mode switch
                {
                    StepMode.Direct => await ExecuteDirectStepAsync(step, index, wispId, parentSessionId, wispNamespace, prior, ct),
                    StepMode.Llm => await ExecuteLlmStepAsync(step, index, definition, wispId, parentSessionId, wispNamespace, prior, ct, llmSessionId),
                    StepMode.Set => await ExecuteSetStepAsync(step, index, wispId, wispNamespace, prior, stepSw, ct),
                    _ => new WispStepResult
                    {
                        StepId = step.Id,
                        StepIndex = index,
                        IsSuccess = false,
                        Error = new WispStepError
                        {
                            Category = FailureCategory.Structural,
                            Message = $"Unknown step mode: {step.Mode}"
                        },
                        Duration = stepSw.Elapsed
                    }
                };
            }
        }
        catch (OperationCanceledException)
        {
            stepResult = new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Error = new WispStepError
                {
                    Category = FailureCategory.External,
                    Message = "Step was cancelled"
                },
                Duration = stepSw.Elapsed
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Wisp {WispId} step {StepId} threw unexpected exception", wispId, step.Id);
            stepResult = new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Error = new WispStepError
                {
                    Category = FailureCategory.External,
                    Message = ex.Message
                },
                Duration = stepSw.Elapsed
            };
        }

        // #899: a step that did its work hands its output on under the name it gave. A save
        // that fails makes the step fail, with its output and calls kept: the work happened.
        if (step.SaveAs is not null && stepResult is { IsSuccess: true, WasSkipped: false })
        {
            try
            {
                // A step with no content still ran: its (empty) output is saved, as it is
                // under the wisp's own key, so a reader of the key finds it.
                var (saveError, evicted) = await WispMemory.SaveAsync(
                    step, stepResult.Content ?? "", wispNamespace, parentSessionId, workingMemory, ct);
                stepResult = saveError is not null
                    ? stepResult with { IsSuccess = false, Error = saveError }
                    : stepResult with { SavedAs = step.SaveAs.Trim(), SaveEvicted = evicted };
            }
            catch (OperationCanceledException)
            {
                stepResult = stepResult with
                {
                    IsSuccess = false,
                    Error = new WispStepError { Category = FailureCategory.External, Message = "Step was cancelled" }
                };
            }
        }

        WispRunContext.Current?.StepFinished(index, step, stepResult, stepSw.Elapsed);
        return stepResult;
    }

    /// <summary>
    /// Runs a <c>Set</c> step (#899): computes its value from earlier steps. No tool is called and
    /// no gate applies, since nothing outside the wisp changes. The value is stored as the
    /// step's output, like a tool's response.
    /// </summary>
    private async Task<WispStepResult> ExecuteSetStepAsync(
        WispStep step,
        int index,
        string wispId,
        string wispNamespace,
        IReadOnlyDictionary<string, WispStepResult> priorResults,
        Stopwatch stepSw,
        CancellationToken ct)
    {
        string? problem = "it has none.";
        JsonElement computed = default;
        if (step.Value is not { } value || !WispValue.TryEvaluate(value, priorResults, out computed, out problem))
        {
            return new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Error = new WispStepError
                {
                    Category = FailureCategory.Data,
                    Message = $"Step '{step.Id}' could not compute its 'value': {problem}"
                },
                Duration = stepSw.Elapsed
            };
        }

        var content = WispValue.ToContent(computed);
        await workingMemory.SetAsync($"{wispNamespace}/{step.Id}/output", content,
            ttl: TimeSpan.FromMinutes(60), category: "wisp-output");

        var writeError = await TryWriteOutputToAsync(step, wispId, content, ct);
        return new WispStepResult
        {
            StepId = step.Id,
            StepIndex = index,
            IsSuccess = writeError is null,
            Content = content,
            ComputedValue = computed.Clone(),
            Error = writeError,
            Duration = stepSw.Elapsed
        };
    }

    private async Task<WispStepResult> ExecuteDirectStepAsync(
        WispStep step,
        int index,
        string wispId,
        string? parentSessionId,
        string wispNamespace,
        IReadOnlyDictionary<string, WispStepResult> priorResults,
        CancellationToken ct)
    {
        var stepSw = Stopwatch.StartNew();

        // Validation, MCP resolution and schema correction happen once, on the step as written.
        // For a for_each step its {{item...}} placeholders stay literal here; they don't change the
        // params' keys, which is all the schema check looks at.
        var prepared = await PrepareDirectStepAsync(step, wispId, parentSessionId, priorResults, ct);
        if (prepared.Error is { } prepareError)
        {
            return new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Error = prepareError,
                Duration = stepSw.Elapsed
            };
        }
        step = prepared.Step;

        if (step.IsIterated)
            return await ExecuteForEachStepAsync(step, prepared.Typed, index, wispId, parentSessionId,
                wispNamespace, priorResults, stepSw, ct);

        var call = await InvokeOnceAsync(step, prepared.Typed, prepared.Route!, $"wisp-{wispId}-{step.Id}",
            itemIndex: null, wispId, parentSessionId, ct);
        stepSw.Stop();

        if (!call.Succeeded)
        {
            return new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Content = call.Content,
                Error = call.Error,
                Duration = stepSw.Elapsed,
                ToolCalls = call.ToolCall is { } failedCall ? [failedCall] : null
            };
        }

        // Always write step output to working memory for inter-step access by LLM steps
        var stepContent = call.Content ?? "";
        var outputKey = $"{wispNamespace}/{step.Id}/output";
        await workingMemory.SetAsync(outputKey, stepContent,
            ttl: TimeSpan.FromMinutes(60), category: "wisp-output");

        // Additionally write to shared volume file if output_to is specified
        if (await TryWriteOutputToAsync(step, wispId, stepContent, ct) is { } writeError)
        {
            return new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Content = call.Content,
                Error = writeError,
                Duration = stepSw.Elapsed,
                ToolCalls = [call.ToolCall!]
            };
        }

        return new WispStepResult
        {
            StepId = step.Id,
            StepIndex = index,
            IsSuccess = true,
            Content = call.Content,
            StructuredContent = call.StructuredContent,
            Duration = stepSw.Elapsed,
            ToolCalls = [call.ToolCall!]
        };
    }

    /// <summary>
    /// A direct step after validation: the step to run (MCP shorthand canonicalized, params
    /// possibly filled or corrected), its typed MCP wrapper if any, and its route — or the error
    /// that stopped it before any tool ran.
    /// </summary>
    private sealed record PreparedDirectStep(
        WispStep Step, McpToolEntry? Typed, ToolRouteResult? Route, WispStepError? Error);

    private static PreparedDirectStep PrepareFailed(WispStep step, WispStepError error) =>
        new(step, null, null, error);

    private static PreparedDirectStep PrepareFailed(WispStep step, ToolRouteResult route) =>
        PrepareFailed(step, new WispStepError
        {
            Category = route.ErrorCategory ?? FailureCategory.Structural,
            Message = route.ErrorMessage!
        });

    private async Task<PreparedDirectStep> PrepareDirectStepAsync(
        WispStep step,
        string wispId,
        string? parentSessionId,
        IReadOnlyDictionary<string, WispStepResult> priorResults,
        CancellationToken ct)
    {

        // Resolve an MCP step to its downstream tool and, when it has one, its typed wrapper
        // (#647). The shorthand ("tool": "server__tool") becomes server + tool here, so validation
        // and recovery below always see the canonical names.
        McpToolEntry? typed = null;
        if (step.Gateway == GatewayType.Mcp && mcpToolDirectory is not null)
        {
            var (resolvedStep, entry, resolveError) = await ResolveMcpStepAsync(step, wispId, ct);
            if (resolveError is not null)
                return PrepareFailed(step, resolveError);
            step = resolvedStep;
            typed = entry?.Wrapper is not null ? entry : null;
        }

        // Route the step to a tool invocation. A for_each step is routed again per item; this
        // pass catches the structural errors (missing tool, agent, script) that don't depend on it.
        var route = GatewayRouter.Route(step, wispId, priorResults, typed);
        if (!route.IsSuccess)
            return PrepareFailed(step, route);

        // Pre-flight schema validation for MCP gateway steps. Catches authoring
        // mistakes (missing required fields, unknown fields under a closed schema)
        // before the tool is invoked, so a silent "empty result" can't be mistaken
        // for a valid answer. On failure, first delegate to IMcpPreflightRecovery —
        // it can silently fill environmental defaults (timeZone, current time) and
        // build an enriched-error context for fields no provider could supply, so
        // the downstream auto-correction LLM call gets the same schema/description/
        // session-history hints McpRecoveryExecutor would surface post-flight. If
        // recovery resolves every missing field the step proceeds without an LLM
        // round-trip; otherwise we fall through to a single focused LLM correction.
        var validation = await McpStepValidator.ValidateDetailedAsync(
            step, toolRegistry, preflightRecovery, ct);
        if (validation.Error is not { } validationError)
            return new PreparedDirectStep(step, typed, route, null);

        string? enrichedContext = null;

        if (preflightRecovery is not null && validation.MissingFields.Count > 0)
        {
            var (filledStep, unresolved, enriched) =
                await TryFillPreflightDefaultsAsync(step, validation.MissingFields, parentSessionId, ct);
            enrichedContext = enriched;

            if (filledStep is not null)
            {
                // Some (possibly all) missing fields filled silently — re-route +
                // re-validate against the merged params. A clean pass proceeds
                // to invocation; otherwise we keep filledStep as the new baseline
                // for the LLM correction so it doesn't have to re-derive defaults.
                step = filledStep;
                route = GatewayRouter.Route(step, wispId, priorResults, typed);
                if (!route.IsSuccess)
                    return PrepareFailed(step, route);
                var afterFill = await McpStepValidator.ValidateDetailedAsync(
                    step, toolRegistry, preflightRecovery, ct);
                if (afterFill.Error is null)
                {
                    logger.LogInformation(
                        "Wisp {WispId} step {StepId}: pre-flight recovery filled environmental defaults for {Server}/{Tool}; proceeding without LLM correction",
                        wispId, step.Id, step.Server, step.Tool);
                    return new PreparedDirectStep(step, typed, route, null);
                }
                // Still failing — carry the residual validation error into auto-correction.
                validationError = afterFill.Error;
            }
        }

        var corrected = await TryAutoCorrectMcpParamsAsync(step, validationError, enrichedContext, ct);
        if (corrected is null)
            return PrepareFailed(step, validationError);

        // Re-route with corrected params. A fresh validation pass proves the
        // correction is schema-clean; if it isn't, bubble the original error
        // rather than trying again.
        step = corrected;
        route = GatewayRouter.Route(step, wispId, priorResults, typed);
        if (!route.IsSuccess)
            return PrepareFailed(step, route);
        var recheck = await McpStepValidator.ValidateAsync(
            step, toolRegistry, preflightRecovery, ct);
        if (recheck is not null)
            return PrepareFailed(step, validationError);
        logger.LogInformation(
            "Wisp {WispId} step {StepId}: auto-corrected schema validation failure for {Server}/{Tool}",
            wispId, step.Id, step.Server, step.Tool);

        return new PreparedDirectStep(step, typed, route, null);
    }

    /// <summary>
    /// The outcome of one tool call made by a direct step: the step's single call, or one element
    /// of a <c>for_each</c> step (#779). <see cref="ToolCall"/> is null when no tool ran (the
    /// executor wasn't registered). <see cref="StructuredContent"/> is the successful response's
    /// typed result (#877), when the tool returned one.
    /// </summary>
    private sealed record DirectCallOutcome(
        bool Succeeded, string? Content, WispStepError? Error, LoopToolCall? ToolCall)
    {
        public JsonElement? StructuredContent { get; init; }

        /// <summary>A <c>for_each</c> element its step's <c>when</c> left out (#899): no call was made.</summary>
        public bool Filtered { get; init; }

        public static DirectCallOutcome FilteredOut { get; } = new(true, null, null, null) { Filtered = true };

        public static DirectCallOutcome Failed(WispStepError error, string? content = null, LoopToolCall? call = null) =>
            new(false, content, error, call);
    }

    /// <summary>
    /// Makes one routed call of a direct step: the consequential-action gate, executor resolution,
    /// the invocation itself, and classification of an error or soft-error response. Shared by
    /// plain direct steps and each element of a <c>for_each</c> step.
    /// </summary>
    private async Task<DirectCallOutcome> InvokeOnceAsync(
        WispStep step,
        McpToolEntry? typed,
        ToolRouteResult route,
        string toolCallId,
        int? itemIndex,
        string wispId,
        string? parentSessionId,
        CancellationToken ct)
    {
        // #685: a direct step runs inside its parent's tool call, under the parent run's
        // consequential-action scope. An external change the originating user message didn't ask
        // for is refused before the tool is resolved or run.
        if (await ActionGateContext.CheckAsync(new GateCall(route.ToolName!, route.Arguments,
                string.IsNullOrWhiteSpace(route.Arguments) ? "{}" : route.Arguments), ct) is { } refusal)
        {
            logger.LogInformation("Wisp {WispId} step {StepId}: {Tool} refused by the consequential-action gate",
                wispId, step.Id, route.ToolName);
            return DirectCallOutcome.Failed(
                new WispStepError
                {
                    Category = FailureCategory.Judgment,
                    Message = refusal,
                    ToolName = route.ToolName
                },
                content: refusal,
                call: NestedCall(step, wispId, route.ToolName, route.Arguments, succeeded: false, itemIndex));
        }

        // Resolve the executor from the registry. MCP management tools (e.g.
        // mcp_invoke_tool) are registered lazily on the first McpServersIndexed
        // message from the bridge, so a step firing in the startup/reconnect window
        // may find them absent. Briefly wait for them to appear before failing.
        // A typed wrapper isn't in the registry in pinned or lazy mode; the directory runs it.
        var executor = typed is not null
            ? mcpToolDirectory!.WrapperExecutor
            : await ResolveExecutorWithReadinessAsync(route.ToolName!, ct);
        if (executor is null)
        {
            var isManagementTool = McpManagementToolNames.Contains(route.ToolName!);
            if (isManagementTool)
            {
                // Transient readiness race, not an authoring bug — classify as
                // External (retryable) so it doesn't pollute the Structural signal.
                logger.LogWarning(
                    "Wisp {WispId} step {StepId}: MCP management tool '{Tool}' not registered after waiting {Wait} — treating as transient (MCP bridge index not yet received)",
                    wispId, step.Id, route.ToolName, options.McpReadinessWait);
                return DirectCallOutcome.Failed(new WispStepError
                {
                    Category = FailureCategory.External,
                    Message = $"MCP management tool '{route.ToolName}' is not registered yet (MCP bridge index not yet received); treating as transient.",
                    ToolName = route.ToolName
                });
            }

            return DirectCallOutcome.Failed(new WispStepError
            {
                Category = FailureCategory.Structural,
                Message = $"Tool '{route.ToolName}' is not registered",
                ToolName = route.ToolName
            });
        }

        // Invoke the tool. Use the parent session id when available so
        // McpRecoveryExecutor's enricher can surface recent same-session tool
        // calls from the agent that spawned this wisp; fall back to wispId to
        // preserve pre-existing behaviour for callers that don't track one.
        var request = new ToolInvokeRequest
        {
            ToolCallId = toolCallId,
            ToolName = route.ToolName!,
            Arguments = route.Arguments,
            SessionId = parentSessionId ?? wispId
        };

        ToolInvokeResponse response;
        try
        {
            response = await executor.ExecuteAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The call was attempted, so it is reported as a failed call: a write that threw has
            // to count toward the batch's failed state-changing calls like one that returned an error.
            logger.LogWarning(ex, "Wisp {WispId} step {StepId}: {Tool} threw", wispId, step.Id, route.ToolName);
            return DirectCallOutcome.Failed(
                new WispStepError
                {
                    Category = FailureCategory.External,
                    Message = ex.Message,
                    ToolName = route.ToolName
                },
                call: NestedCall(step, wispId, route.ToolName, route.Arguments, succeeded: false, itemIndex));
        }

        // #665: a direct step runs outside any agent loop, so record its artifact here.
        try
        {
            sessionWorkRegistry?.RecordToolCall(request.SessionId!, route.ToolName!,
                SessionWorkRegistry.ParseArguments(route.Arguments), succeeded: !response.IsError);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Wisp {WispId}: could not record step {StepId} in the session work registry", wispId, step.Id);
        }

        if (response.IsError)
        {
            // Classify: tool returned an error
            var category = ClassifyToolError(response.Content);
            return DirectCallOutcome.Failed(
                new WispStepError
                {
                    Category = category,
                    Message = response.Content ?? "Tool returned an error with no message",
                    ToolName = route.ToolName
                },
                content: response.Content,
                call: NestedCall(step, wispId, route.ToolName, route.Arguments, succeeded: false, itemIndex));
        }

        // "Soft" error detection: some MCP servers return 200 OK with a body like
        // {"error":"accountId is required"} instead of an MCP-transport error.
        // Without this check the wisp treats the error text as valid output and
        // propagates it to downstream steps.
        // #783: the same goes for an HTTP-style error body such as GitHub's
        // {"message":"Not Found","status":"404"}.
        var softError = TryExtractSoftError(response.Content);
        if (softError is not null)
        {
            return DirectCallOutcome.Failed(
                new WispStepError
                {
                    Category = softError.Category ?? ClassifyToolError(softError.Message),
                    Message = softError.Message,
                    ToolName = route.ToolName
                },
                content: response.Content,
                call: NestedCall(step, wispId, route.ToolName, route.Arguments, succeeded: false, itemIndex));
        }

        RecordFetch(step, route, wispId, itemIndex);

        return new DirectCallOutcome(true, response.Content, null,
            NestedCall(step, wispId, route.ToolName, route.Arguments, succeeded: true, itemIndex))
        {
            StructuredContent = response.StructuredContent
        };
    }

    /// <summary>
    /// #847: records a successful direct call in the parent run's fetch registry, so a later call of
    /// the same tool with the same arguments — by the parent or by a worker it spawns — is told the
    /// data is already in this step's output. A state-changing call forgets that server's reads.
    /// </summary>
    /// <summary>
    /// The shortest a step output can stay in working memory: written for 60 minutes, then cut to
    /// <see cref="SuccessTtl"/> when the wisp succeeds. A repeat after this is no longer pointed at
    /// the key, which may have expired.
    /// </summary>
    private TimeSpan OutputKeyLifetime =>
        SuccessTtl < StepOutputTtl ? SuccessTtl : StepOutputTtl;

    private static readonly TimeSpan StepOutputTtl = TimeSpan.FromMinutes(60);

    private TimeSpan SuccessTtl => options.SuccessOutputTtl > TimeSpan.Zero
        ? options.SuccessOutputTtl
        : TimeSpan.FromMinutes(5);

    private void RecordFetch(WispStep step, ToolRouteResult route, string wispId, int? itemIndex)
    {
        if (RunFetchRegistryContext.Value is not { } registry || string.IsNullOrEmpty(route.ToolName))
            return;
        try
        {
            var where = itemIndex is { } i
                ? $"by wisp {wispId} step {step.Id} (item {i})"
                : $"by wisp {wispId} step {step.Id}";
            registry.Observe(route.ToolName, route.Arguments, succeeded: true, where,
                key: $"wisp/{wispId}/{step.Id}/output", keyLifetime: OutputKeyLifetime);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Wisp {WispId} step {StepId}: could not record the fetch", wispId, step.Id);
        }
    }

    /// <summary>
    /// Runs a <c>for_each</c> step (#779): the prepared step once per element of the source array,
    /// with zero LLM tokens. Elements run up to the step's <c>concurrency</c> at a time; the result
    /// is a JSON array of per-element outcomes in input order, whatever order they finished in.
    /// </summary>
    private async Task<WispStepResult> ExecuteForEachStepAsync(
        WispStep step,
        McpToolEntry? typed,
        int index,
        string wispId,
        string? parentSessionId,
        string wispNamespace,
        IReadOnlyDictionary<string, WispStepResult> priorResults,
        Stopwatch stepSw,
        CancellationToken ct)
    {
        WispStepResult Failed(FailureCategory category, string message) => new()
        {
            StepId = step.Id,
            StepIndex = index,
            IsSuccess = false,
            Error = new WispStepError { Category = category, Message = message },
            Duration = stepSw.Elapsed
        };

        if (!GatewayRouter.TryResolveForEachSource(step.ForEach, priorResults, out var source, out var sourceError))
            return Failed(FailureCategory.Data, sourceError);

        var items = source.EnumerateArray().ToList();
        var ceiling = Math.Max(1, options.ForEachMaxItemsCeiling);
        var maxItems = Math.Min(step.MaxItems ?? options.ForEachDefaultMaxItems, ceiling);

        // Over the cap fails the step before anything runs. Running only the first N would leave
        // the rest undone while the step reads as complete.
        if (items.Count > maxItems)
        {
            var raise = maxItems < ceiling
                ? $"Raise 'max_items' (the ceiling is {ceiling}) or narrow the source"
                : $"{ceiling} is the ceiling, so narrow the source";
            return Failed(FailureCategory.Data,
                $"'for_each' source {step.ForEach} has {items.Count} items, more than this step's limit of {maxItems}. " +
                $"Nothing was run. {raise} (a smaller page size, a stricter search), or split the work across wisps.");
        }

        var concurrency = Math.Clamp(step.Concurrency ?? 1, 1, Math.Max(1, options.ForEachMaxConcurrency));
        var continueOnFailure = step.ContinuesOnItemFailure;

        // #899: whether this step iterates another for_each step's entries (chained fan-out).
        var overEntries = GatewayRouter.TryParseForEachSource(step.ForEach, out var sourceStepId, out var sourceStepPath)
                          && sourceStepPath is null
                          && priorResults.TryGetValue(sourceStepId, out var sourceStep) && sourceStep.ItemOutcome is not null;

        // #899: a guard that reads the element is a filter, evaluated for each one.
        var elementGuard = step.When is { } guard && WispCondition.ReadsElement(guard, step.As) ? guard : (JsonElement?)null;

        logger.LogInformation(
            "Wisp {WispId} step {StepId}: for_each over {Count} item(s), concurrency {Concurrency}, on_item_failure={Mode}",
            wispId, step.Id, items.Count, concurrency, continueOnFailure ? "continue" : "abort");

        // Null until an element has run; one left null never ran (abort stopped launches).
        var outcomes = new DirectCallOutcome?[items.Count];
        using var abort = new CancellationTokenSource(); // a flag only: in-flight elements are never cancelled
        using var slots = new SemaphoreSlim(concurrency);
        var running = new List<Task>(items.Count);
        var cancelled = false; // set when cancellation stopped a launch or an item's call

        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                await slots.WaitAsync(ct);
                if (abort.IsCancellationRequested)
                {
                    slots.Release();
                    break;
                }
                running.Add(RunItemAsync(i));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stop launching; the items already done are reported below.
            cancelled = true;
        }
        finally
        {
            // Wait for the items already running, cancelled or not: they use the semaphore and
            // flag disposed when this method returns. RunItemAsync catches everything.
            await Task.WhenAll(running);
        }
        stepSw.Stop();

        async Task RunItemAsync(int i)
        {
            try
            {
                var item = new ForEachItem(items[i], i, step.As);
                if (elementGuard is { } condition)
                {
                    var keep = WispCondition.Evaluate(condition, priorResults, item, out var problem);
                    if (keep == false)
                    {
                        outcomes[i] = DirectCallOutcome.FilteredOut;
                        return;
                    }
                    if (keep is null)
                    {
                        outcomes[i] = DirectCallOutcome.Failed(new WispStepError
                        {
                            Category = FailureCategory.Data,
                            Message = $"could not evaluate 'when': {problem}"
                        });
                        if (!continueOnFailure)
                            abort.Cancel();
                        return;
                    }
                }

                // #899: in a chained step, an entry whose first call failed has no result, so a
                // template reading it can't be filled and would reach the tool as its own text.
                // That element is failed instead, with no call made. (A plain for_each keeps the
                // #779 rule: an unresolved template is left as written.)
                if (overEntries && ForEachStepValidator.UnresolvedForElement(step, item) is { } unresolved)
                {
                    outcomes[i] = DirectCallOutcome.Failed(new WispStepError
                    {
                        Category = FailureCategory.Data,
                        Message = $"{unresolved} did not resolve for this element, so no call was made. " +
                                  (items[i].ValueKind == JsonValueKind.Object
                                      ? $"The element has: {string.Join(", ", items[i].EnumerateObject().Select(p => p.Name).Take(20))}."
                                      : $"The element is a JSON {items[i].ValueKind.ToString().ToLowerInvariant()}.")
                    });
                    if (!continueOnFailure)
                        abort.Cancel();
                    return;
                }

                var route = GatewayRouter.Route(step, wispId, priorResults, typed, item);
                var outcome = route.IsSuccess
                    ? await InvokeOnceAsync(step, typed, route, ItemToolCallId(wispId, step.Id, i), i, wispId, parentSessionId, ct)
                    : DirectCallOutcome.Failed(new WispStepError
                    {
                        Category = route.ErrorCategory ?? FailureCategory.Structural,
                        Message = route.ErrorMessage!
                    });
                outcomes[i] = outcome;

                // Items are not written to working memory one by one: a wisp's namespace holds a
                // limited number of entries, and a large fan-out would push out the aggregate and
                // later steps' outputs. The aggregate below carries every item's result.
                if (!outcome.Succeeded && !continueOnFailure)
                    abort.Cancel();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                outcomes[i] = DirectCallOutcome.Failed(new WispStepError
                {
                    Category = FailureCategory.External,
                    Message = "Step was cancelled"
                });
                cancelled = true;
                abort.Cancel();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Wisp {WispId} step {StepId}: item {Index} threw", wispId, step.Id, i);
                outcomes[i] = DirectCallOutcome.Failed(new WispStepError
                {
                    Category = FailureCategory.External,
                    Message = ex.Message
                });
                if (!continueOnFailure)
                    abort.Cancel();
            }
            finally
            {
                slots.Release();
                // #933: the UI's card shows "item 12 of 40 · 1 failed" (coalesced by the run).
                WispRunContext.Current?.ItemDone(step.Id, items.Count, failed: outcomes[i] is { Succeeded: false });
            }
        }

        var failedIndices = new List<int>();
        var succeeded = 0;
        var skipped = 0;
        var filtered = 0;
        for (var i = 0; i < outcomes.Length; i++)
        {
            if (outcomes[i] is null) skipped++;
            else if (outcomes[i]!.Filtered) filtered++;
            else if (outcomes[i]!.Succeeded) succeeded++;
            else failedIndices.Add(i);
        }

        var itemOutcome = new ForEachItemOutcome(
            items.Count, succeeded, failedIndices.Count, skipped, failedIndices, continueOnFailure, filtered);
        // #899: with 'carry', each entry also holds its source element (or the chosen fields),
        // so a for_each over this result can read what the element was, not only what came back.
        var sources = step.Carry is { } carry
            ? items.Select(element => ForEachStepValidator.Carried(carry, element)).ToList()
            : null;
        var content = BuildForEachContent(outcomes, sources);
        var toolCalls = outcomes.Where(o => o?.ToolCall is not null).Select(o => o!.ToolCall!).ToList();

        logger.LogInformation(
            "Wisp {WispId} step {StepId}: for_each finished, {Succeeded} of {Count} item(s) succeeded, {Failed} failed, {Skipped} not run",
            wispId, step.Id, succeeded, items.Count, failedIndices.Count, skipped);

        // Filtered elements are neither successes nor failures: a step whose guard kept nothing
        // did what it was asked.
        var isSuccess = !cancelled && (continueOnFailure
            ? failedIndices.Count == 0 || succeeded > 0
            : failedIndices.Count == 0);

        // The aggregate is the step's output, like a single call's response. It is kept on failure
        // too, so the parent can see which items did their work before deciding what to redo.
        await workingMemory.SetAsync($"{wispNamespace}/{step.Id}/output", content,
            ttl: TimeSpan.FromMinutes(60), category: "wisp-output");

        if (!isSuccess)
        {
            WispStepError error;
            if (cancelled)
            {
                error = new WispStepError
                {
                    Category = FailureCategory.External,
                    Message = $"Step was cancelled after {succeeded} of {items.Count} items succeeded " +
                              $"({failedIndices.Count} failed or were cancelled, {skipped} not run). " +
                              "The step output lists which items completed."
                };
            }
            else
            {
                var first = failedIndices[0];
                var firstError = outcomes[first]!.Error!;
                var summary = continueOnFailure
                    ? $"All {items.Count} items failed. Item {first}: "
                    : $"Item {first} of {items.Count} failed (on_item_failure: abort; {succeeded} succeeded, {skipped} not run): ";
                error = firstError with { Message = summary + firstError.Message };
            }

            return new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Content = content,
                Error = error,
                Duration = stepSw.Elapsed,
                ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
                ItemOutcome = itemOutcome
            };
        }

        // A failed write leaves the step failed but keeps every item's outcome and call: their
        // changes already happened, and a retry must not repeat them blindly.
        if (await TryWriteOutputToAsync(step, wispId, content, ct) is { } writeError)
        {
            return new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Content = content,
                Error = writeError,
                Duration = stepSw.Elapsed,
                ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
                ItemOutcome = itemOutcome
            };
        }

        return new WispStepResult
        {
            StepId = step.Id,
            StepIndex = index,
            IsSuccess = true,
            Content = content,
            Duration = stepSw.Elapsed,
            ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
            ItemOutcome = itemOutcome
        };
    }

    /// <summary>
    /// The tool-call id of one <c>for_each</c> item. Some executors correlate a reply by this id
    /// alone (<c>MessageBusScriptRunner</c>), so it must never equal another call's id: a plain
    /// <c>{step}-{index}</c> suffix would match a later step named, say, <c>fetch-0</c>, and a late
    /// reply to a timed-out item could complete that step. The random suffix keeps every item's id
    /// unique; the index stays readable in logs.
    /// </summary>
    internal static string ItemToolCallId(string wispId, string stepId, int index) =>
        $"wisp-{wispId}-{stepId}-item{index}-{Guid.NewGuid().ToString("N")[..8]}";

    private static readonly JsonWriterOptions ForEachWriterOptions = new()
    {
        // The aggregate is read by later steps and by the model; keep text readable.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// A <c>for_each</c> step's result (#779): one entry per element, in input order.
    /// <c>{"index":0,"ok":true,"result":...}</c> carries the call's output (as its JSON value when
    /// it parses as JSON, scalars included, otherwise as a string); a failed element has <c>"ok":false</c> with its
    /// <c>error</c> and <c>category</c>; one that never ran has <c>"skipped":true</c>, with
    /// <c>"reason":"when"</c> when the step's guard left it out (#899). With <c>carry</c>, every
    /// entry also has <c>"source"</c>: its element, or the fields of it the step chose to keep.
    /// </summary>
    internal static string BuildForEachContent(
        IReadOnlyList<(bool Ran, bool Ok, string? Result, WispStepError? Error)> entries,
        IReadOnlySet<int>? filtered = null,
        IReadOnlyList<JsonElement>? sources = null)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, ForEachWriterOptions))
        {
            writer.WriteStartArray();
            for (var i = 0; i < entries.Count; i++)
            {
                var (ran, ok, result, error) = entries[i];
                writer.WriteStartObject();
                writer.WriteNumber("index", i);
                var filteredOut = filtered?.Contains(i) == true;
                writer.WriteBoolean("ok", ran && ok && !filteredOut);
                if (sources is not null && i < sources.Count)
                {
                    // On every entry, failed and skipped ones too: what to retry is the source.
                    writer.WritePropertyName("source");
                    sources[i].WriteTo(writer);
                }
                if (filteredOut)
                {
                    writer.WriteBoolean("skipped", true);
                    writer.WriteString("reason", WispCondition.SkippedByWhen);
                }
                else if (!ran)
                {
                    writer.WriteBoolean("skipped", true);
                }
                else if (ok)
                {
                    writer.WritePropertyName("result");
                    WriteResultValue(writer, result);
                }
                else
                {
                    writer.WriteString("error", error?.Message ?? "unknown error");
                    if (error is not null)
                        writer.WriteString("category", error.Category.ToString());
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string BuildForEachContent(DirectCallOutcome?[] outcomes, IReadOnlyList<JsonElement>? sources) =>
        BuildForEachContent(outcomes
            .Select(o => (o is not null, o?.Succeeded == true, o?.Content, o?.Error))
            .ToList(),
            outcomes.Select((o, i) => (o, i)).Where(x => x.o?.Filtered == true).Select(x => x.i).ToHashSet(),
            sources);

    private static void WriteResultValue(Utf8JsonWriter writer, string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
        {
            writer.WriteStringValue(result ?? "");
            return;
        }

        // Any JSON value keeps its type — an object, an array, 42, true, null, or a quoted string
        // (which then appears unquoted). Plain text becomes a string.
        try
        {
            using var doc = JsonDocument.Parse(result);
            doc.RootElement.WriteTo(writer);
        }
        catch (JsonException)
        {
            writer.WriteStringValue(result);
        }
    }

    /// <summary>
    /// A direct step's tool call as reported on the parent's <c>spawn_wisps</c> call (#686). An MCP
    /// step routed through <c>mcp_invoke_tool</c> is named <c>{server}__{tool}</c>, like its typed
    /// wrapper, so the evaluator and the side-effect classifier see the downstream tool.
    /// </summary>
    internal static LoopToolCall NestedCall(
        WispStep step, string wispId, string? toolName, string? arguments, bool succeeded, int? itemIndex = null)
    {
        var name = string.Equals(toolName, "mcp_invoke_tool", StringComparison.OrdinalIgnoreCase)
                   && !string.IsNullOrEmpty(step.Server) && !string.IsNullOrEmpty(step.Tool)
            ? $"{step.Server}__{step.Tool}"
            : toolName ?? step.Tool ?? step.Id;
        var args = arguments is { Length: > MaxNestedArgumentChars } ? arguments[..MaxNestedArgumentChars] : arguments;
        var where = itemIndex is { } i ? $"wisp {wispId} step {step.Id} item {i}" : $"wisp {wispId} step {step.Id}";
        return new LoopToolCall(name, args, succeeded) { Detail = where };
    }

    private async Task<WispStepResult> ExecuteLlmStepAsync(
        WispStep step,
        int index,
        WispDefinition definition,
        string wispId,
        string? parentSessionId,
        string wispNamespace,
        IReadOnlyDictionary<string, WispStepResult> priorResults,
        CancellationToken ct,
        string? sessionId = null)
    {
        var stepSw = Stopwatch.StartNew();

        if (string.IsNullOrEmpty(step.Prompt))
        {
            return new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Error = new WispStepError
                {
                    Category = FailureCategory.Structural,
                    Message = "LLM mode steps require a 'prompt' field"
                },
                Duration = stepSw.Elapsed
            };
        }

        // Build minimal chat messages: wisp directives + step prompt
        var chatMessages = new List<ChatMessage>
        {
            new(ChatRole.System, WispDirectives)
        };

        // Handle input_from: inject prior step data or shared volume content into the prompt
        var userPrompt = step.Prompt;
        if (!string.IsNullOrEmpty(step.InputFrom))
        {
            var inputContent = await ResolveInputFromAsync(step.InputFrom, wispNamespace, priorResults, definition, ct);
            if (inputContent is not null)
            {
                if (inputContent.Length <= InputChunkingThreshold)
                {
                    // Small content: inject directly into the prompt
                    userPrompt += $"\n\n## Input Data\n\n{inputContent}";
                }
                else
                {
                    // Large content: chunk into working memory, give LLM the index
                    var chunkIndex = await ChunkIntoWorkingMemoryAsync(
                        inputContent, wispNamespace, step.Id, ct);
                    userPrompt += $"\n\n## Input Data\n\n{chunkIndex}";
                }
            }
        }
        else if (priorResults.Count > 0)
        {
            // No explicit input_from — auto-inject prior step results so the LLM
            // has context without needing to guess at working memory keys
            var priorData = new StringBuilder();
            priorData.AppendLine("## Prior Step Results");
            priorData.AppendLine();
            foreach (var (stepId, prior) in priorResults)
            {
                if (!prior.IsSuccess || prior.WasSkipped || prior.Content is null)
                    continue;
                priorData.AppendLine($"### Step: {stepId}");
                priorData.AppendLine();
                priorData.AppendLine(prior.Content.Length > 4_000
                    ? prior.Content[..4_000] + $"\n\n... (truncated, {prior.Content.Length:N0} chars total — use get_from_working_memory if you need the full content)"
                    : prior.Content);
                priorData.AppendLine();
            }

            var injected = priorData.ToString().Trim();
            if (injected.Length > "## Prior Step Results".Length + 5)
            {
                userPrompt += $"\n\n{injected}";
            }
        }

        chatMessages.Add(new ChatMessage(ChatRole.User, userPrompt));

        // Build scoped tool set for the LLM step
        var scopedTools = BuildLlmStepTools(definition, wispNamespace, parentSessionId);

        var chatOptions = new ChatOptions
        {
            Tools = scopedTools
        };

        // Run with minimal AgentLoopRunner config: Low tier, no follow-up, no completion eval.
        // The diagnostics carry the run's ledger out, so the step's calls can be reported (#686).
        var diagnostics = new LoopDiagnostics();
        string llmOutput;
        try
        {
            llmOutput = await agentLoopRunner.RunAsync(
                // #901: a member of a parallel group has its own session id, so concurrent loops
                // of one wisp don't share run-scoped state.
                chatMessages, chatOptions, sessionId ?? wispId,
                tier: ModelTier.Low,
                enableFollowUp: false,
                enableCompletionEval: false,
                diagnostics: diagnostics,
                cancellationToken: ct,
                // #847: the step's fetches count toward the run that spawned the wisp.
                fetchRegistry: RunFetchRegistryContext.Value);
        }
        catch (Exception ex)
        {
            stepSw.Stop();
            return new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Error = new WispStepError
                {
                    Category = FailureCategory.Judgment,
                    Message = $"LLM step failed: {ex.Message}"
                },
                Duration = stepSw.Elapsed,
                ToolCalls = LlmStepCalls(diagnostics, wispId, step)
            };
        }

        stepSw.Stop();

        // #686: a loop that ended normally has still failed when every state-changing call it made
        // failed. Its output would describe work that did not happen.
        var stepCalls = LlmStepCalls(diagnostics, wispId, step);
        if (AllStateChangesFailed(stepCalls, ToolEffects) is { } writeFailure)
        {
            logger.LogWarning("Wisp {WispId} LLM step {StepId}: {Error}", wispId, step.Id, writeFailure.Message);
            return new WispStepResult
            {
                StepId = step.Id,
                StepIndex = index,
                IsSuccess = false,
                Content = llmOutput,
                Error = writeFailure,
                Duration = stepSw.Elapsed,
                ToolCalls = stepCalls
            };
        }

        // Always write step output to working memory for inter-step access
        var llmOutputKey = $"{wispNamespace}/{step.Id}/output";
        await workingMemory.SetAsync(llmOutputKey, llmOutput,
            ttl: TimeSpan.FromMinutes(60), category: "wisp-output");

        // Additionally write to shared volume file if output_to is specified
        if (!string.IsNullOrEmpty(step.OutputTo))
        {
            await WriteToSharedVolumeAsync(step.OutputTo, llmOutput, ct);
            logger.LogDebug("Wisp {WispId} step {StepId} wrote LLM output to shared volume: {Path}",
                wispId, step.Id, step.OutputTo);
        }

        return new WispStepResult
        {
            StepId = step.Id,
            StepIndex = index,
            IsSuccess = true,
            Content = llmOutput,
            Duration = stepSw.Elapsed,
            ToolCalls = stepCalls
        };
    }

    /// <summary>
    /// The error for an LLM step whose state-changing calls all failed (#686), or null when it made
    /// none or at least one succeeded. Such a loop still ends normally, and its output then
    /// describes writes that never happened.
    /// </summary>
    internal static WispStepError? AllStateChangesFailed(IReadOnlyList<LoopToolCall>? calls,
        ToolEffectClassifier? effects = null)
    {
        var changing = calls?.Where((effects ?? ToolEffectClassifier.Heuristic).IsSideEffecting).ToList() ?? [];
        if (changing.Count == 0 || changing.Any(c => c.Succeeded))
            return null;
        return new WispStepError
        {
            Category = FailureCategory.External,
            Message = $"All {changing.Count} state-changing tool call(s) of this step failed " +
                      $"({string.Join(", ", changing.Select(c => c.Name).Distinct())}).",
            ToolName = changing[0].Name
        };
    }

    /// <summary>
    /// The substantive tool calls an LLM step's loop made (#686), tagged with the wisp and step, or
    /// null when there were none. Bookkeeping such as working memory and the plan is left out.
    /// </summary>
    private static IReadOnlyList<LoopToolCall>? LlmStepCalls(LoopDiagnostics diagnostics, string wispId, WispStep step)
    {
        if (diagnostics.ToolCallLedger is not { } ledger) return null;
        var where = $"wisp {wispId} step {step.Id}";
        var calls = CompletionEvalTriggers.SubstantiveCalls(ledger.Snapshot())
            .Select(c => c with { Detail = c.Detail is null ? where : $"{where}: {c.Detail}" })
            .ToList();
        return calls.Count > 0 ? calls : null;
    }

    /// <summary>
    /// Builds the scoped tool set for an LLM step. Includes:
    /// - All tools implied by direct steps' gateway declarations
    /// - Tools listed in the top-level 'tools' array
    /// - Working memory tools (GetFromWorkingMemory, SearchWorkingMemory)
    /// </summary>
    internal List<AITool> BuildLlmStepTools(WispDefinition definition, string wispNamespace, string? parentSessionId)
    {
        var tools = new List<AITool>();
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // MCP tools are offered typed (#647): the small wisp model gets the tool by name with its
        // own schema instead of the generic mcp_invoke_tool, which weak models call badly (#618).
        // mcp_invoke_tool joins only for a tool that has no typed wrapper.
        var needsInvokeTool = false;

        foreach (var s in definition.Steps.Where(s => s.Mode == StepMode.Direct))
        {
            if (s.Gateway == GatewayType.Mcp)
            {
                if (McpStepResolver.TryResolve(s, mcpToolDirectory) is { Wrapper: not null } entry)
                    AddTyped(entry);
                else
                    needsInvokeTool = true;
                continue;
            }

            if (GatewayRouter.GetToolName(s) is { } name)
                AddRegistry(name);
        }

        // Top-level tools: a registry tool, a typed MCP tool name, or an MCP server name (all of
        // that server's typed tools).
        foreach (var name in definition.Tools ?? [])
        {
            if (string.IsNullOrWhiteSpace(name) || AddRegistry(name) || mcpToolDirectory is null)
                continue;

            if (mcpToolDirectory.Resolve(null, name) is { Wrapper: not null } typedTool)
            {
                AddTyped(typedTool);
                continue;
            }

            var serverTools = mcpToolDirectory.ForServer(name);
            foreach (var entry in serverTools.Where(e => e.Wrapper is not null))
                AddTyped(entry);
            if (serverTools.Count == 0)
                logger.LogDebug("Wisp {WispNamespace}: tool '{Name}' is not a registered tool, typed MCP tool or MCP server", wispNamespace, name);
        }

        if (needsInvokeTool)
            AddRegistry("mcp_invoke_tool");

        // Add working memory tools scoped to wisp namespace
        var wmTools = new WorkingMemoryTools(workingMemory, wispNamespace, logger);
        tools.AddRange(wmTools.Tools);

        return tools;

        bool AddRegistry(string name)
        {
            var registration = toolRegistry.GetTools().FirstOrDefault(r =>
                string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))
                // #922: a saved wisp may still list a renamed tool by its old name (one release).
                ?? (ToolNameAliases.NewName(name) is { } newName
                    ? toolRegistry.GetTools().FirstOrDefault(r =>
                        string.Equals(r.Name, newName, StringComparison.OrdinalIgnoreCase))
                    : null);
            if (registration is null || toolRegistry.GetExecutor(registration.Name) is not { } executor)
                return false;

            if (added.Add(registration.Name))
            {
                tools.Add(new WispRegistryToolFunction(registration, executor,
                    wispId: wispNamespace, parentSessionId: parentSessionId));
            }
            return true;
        }

        void AddTyped(McpToolEntry entry)
        {
            if (added.Add(entry.Wrapper!.Name))
            {
                tools.Add(new WispRegistryToolFunction(entry.Wrapper, mcpToolDirectory!.WrapperExecutor,
                    wispId: wispNamespace, parentSessionId: parentSessionId));
            }
        }
    }

    /// <summary>
    /// Resolves an MCP step through the tool directory (#647). A step with <c>server</c> resolves
    /// to its tool, typed or not; one the directory doesn't know yet routes through
    /// <c>mcp_invoke_tool</c> as before. The shorthand (typed name, no server) has no such fallback,
    /// so it waits up to <see cref="WispOptions.McpReadinessWait"/> for the wrappers to be indexed —
    /// they arrive with the bridge's first index — and then fails as an authoring error.
    /// </summary>
    private async Task<(WispStep Step, McpToolEntry? Entry, WispStepError? Error)> ResolveMcpStepAsync(
        WispStep step, string wispId, CancellationToken ct)
    {
        var entry = McpStepResolver.TryResolve(step, mcpToolDirectory);
        var shorthand = McpStepResolver.IsShorthand(step);

        if (entry is null && shorthand)
        {
            var deadline = DateTime.UtcNow + options.McpReadinessWait;
            while (entry is null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(McpReadinessPollInterval, ct);
                entry = McpStepResolver.TryResolve(step, mcpToolDirectory);
            }
        }

        if (entry is null)
        {
            if (!shorthand)
                return (step, null, null);

            logger.LogWarning(
                "Wisp {WispId} step {StepId}: '{Tool}' is not a typed MCP tool", wispId, step.Id, step.Tool);
            return (step, null, new WispStepError
            {
                Category = FailureCategory.Structural,
                Message = $"'{step.Tool}' isn't a typed MCP tool. Use a typed tool name from your tool list " +
                          "(server__tool), or give 'server' together with the server's own tool name.",
                ToolName = step.Tool
            });
        }

        return (McpStepResolver.Canonicalize(step, entry), entry, null);
    }

    /// <summary>
    /// Resolves an input_from reference to actual content. Resolution order:
    /// 1. Template references like {{steps.id.result}}
    /// 2. Prior step's working memory output (if a step wrote to this output_to path)
    /// 3. Shared volume file read (if path is a file on the shared volume)
    /// </summary>
    private async Task<string?> ResolveInputFromAsync(
        string inputFrom,
        string wispNamespace,
        IReadOnlyDictionary<string, WispStepResult> priorResults,
        WispDefinition definition,
        CancellationToken ct)
    {
        // 1. Check if it's a template reference like {{steps.id.result}}
        var resolved = GatewayRouter.ResolveTemplateString(inputFrom, priorResults, definition);
        if (resolved != inputFrom)
            return resolved;

        // 2. Check if a prior step wrote to this exact output_to path — use in-memory content
        foreach (var step in definition.Steps)
        {
            if (string.Equals(step.OutputTo, inputFrom, StringComparison.OrdinalIgnoreCase)
                && priorResults.TryGetValue(step.Id, out var priorResult)
                && priorResult.Content is not null)
            {
                return priorResult.Content;
            }
        }

        // 3. Read from shared volume as a file path
        var fileContent = await ReadFromSharedVolumeAsync(inputFrom, ct);
        if (fileContent is not null)
        {
            logger.LogDebug("Wisp read input_from shared volume: {Path} ({Length} chars)",
                inputFrom, fileContent.Length);
            return fileContent;
        }

        return null;
    }

    /// <summary>
    /// Chunks large content into working memory and returns an index table
    /// that the LLM can use with GetFromWorkingMemory to access individual chunks.
    /// </summary>
    private async Task<string> ChunkIntoWorkingMemoryAsync(
        string content, string wispNamespace, string stepId, CancellationToken ct)
    {
        var chunks = ContentChunker.Chunk(content, ChunkMaxLength);
        var runId = Guid.NewGuid().ToString("N")[..8];
        var keyBase = $"{wispNamespace}/input-{stepId}-{runId}";

        // #801: only what was actually stored is listed; a shortfall is said out loud.
        var stored = await ChunkedContentStore.StoreAsync(workingMemory, keyBase, chunks, WispChunkTtl, category: "wisp-input");
        var chunkKeys = stored.StoredKeys;

        // Build LLM-friendly index table
        var sb = new StringBuilder();
        sb.AppendLine($"Input data is large ({content.Length:N0} chars) and has been split into {chunks.Count} chunk(s).");
        if (stored.ShortfallNote is { } shortfall)
            sb.AppendLine(shortfall);
        if (stored.IndexKey is { } indexKey)
            sb.AppendLine($"A document outline is stored at key `{indexKey}` — retrieve it with get_from_working_memory.");
        sb.AppendLine("Call get_from_working_memory(key) for each relevant chunk BEFORE drawing conclusions.");
        sb.AppendLine();
        sb.AppendLine("| # | Heading | Key |");
        sb.AppendLine("|---|---------|-----|");

        for (var i = 0; i < chunkKeys.Count; i++)
        {
            var label = string.IsNullOrWhiteSpace(chunks[i].Heading) ? $"Part {i}" : chunks[i].Heading;
            sb.AppendLine($"| {i} | {label} | `{chunkKeys[i]}` |");
        }

        logger.LogInformation("Wisp chunked input for step {StepId}: {Length:N0} chars → {Count} chunk(s)",
            stepId, content.Length, chunks.Count);

        return sb.ToString().Trim();
    }

    // ── Shared volume file I/O ─────────────────────────────────────────────

    /// <summary>
    /// Writes a direct step's output to its <c>output_to</c> file, if it has one. Returns the error
    /// when the write fails — a directory at the path, a read-only volume, cancellation — so the
    /// caller can fail the step while keeping the tool calls that already ran. Thrown out of the
    /// step, the failure would replace the step result and lose that evidence.
    /// </summary>
    private async Task<WispStepError?> TryWriteOutputToAsync(
        WispStep step, string wispId, string content, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(step.OutputTo))
            return null;

        try
        {
            await WriteToSharedVolumeAsync(step.OutputTo, content, ct);
            logger.LogDebug("Wisp {WispId} step {StepId} wrote output to shared volume: {Path}",
                wispId, step.Id, step.OutputTo);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Wisp {WispId} step {StepId}: writing output_to '{Path}' failed",
                wispId, step.Id, step.OutputTo);
            var reason = ex is OperationCanceledException
                ? "the step was cancelled while writing it"
                : ex.Message;
            return new WispStepError
            {
                Category = FailureCategory.External,
                Message = $"The step's tool call(s) ran, but writing their output to output_to '{step.OutputTo}' " +
                          $"failed: {reason}. The step output and calls are kept; don't repeat the calls that succeeded."
            };
        }
    }

    private async Task WriteToSharedVolumeAsync(string relativePath, string content, CancellationToken ct)
    {
        if (options.SharedVolumePath is null)
            return;

        var fullPath = SafeResolvePath(options.SharedVolumePath, relativePath);
        if (fullPath is null)
        {
            logger.LogWarning("Wisp output_to path escapes shared volume, skipping write: {Path}", relativePath);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllTextAsync(fullPath, content, ct);

        // Make files world-writable so other containers sharing the volume
        // (script pods, MCP servers) can read and overwrite them regardless
        // of which user created them.
        try
        {
            File.SetUnixFileMode(fullPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        }
        catch
        {
            // Non-Unix platforms or permission errors — best-effort only.
        }
    }

    private async Task<string?> ReadFromSharedVolumeAsync(string relativePath, CancellationToken ct)
    {
        if (options.SharedVolumePath is null)
            return null;

        var fullPath = SafeResolvePath(options.SharedVolumePath, relativePath);
        if (fullPath is null)
            return null;

        if (!File.Exists(fullPath))
            return null;

        return await File.ReadAllTextAsync(fullPath, ct);
    }

    internal static string? SafeResolvePath(string basePath, string relativePath)
    {
        var fullBase = Path.GetFullPath(basePath);
        var fullPath = Path.GetFullPath(Path.Combine(fullBase, relativePath.TrimEnd('/', '\\')));
        return fullPath.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase) ? fullPath : null;
    }

    /// <summary>
    /// A soft error found in a nominally successful tool response. <see cref="Category"/> is set
    /// when the body itself says what kind of failure it is (an HTTP status); when it is
    /// <c>null</c> the caller classifies <see cref="Message"/> by its text.
    /// </summary>
    internal sealed record SoftError(string Message, FailureCategory? Category);

    /// <summary>
    /// Inspects a (nominally successful) tool response body for a "soft error": an error some MCP
    /// servers return as ordinary content instead of flagging the result as an error. Two
    /// top-level JSON object shapes are recognised:
    /// <list type="bullet">
    /// <item>a string <c>error</c> property, e.g. <c>{"error":"accountId is required"}</c>;</item>
    /// <item>an HTTP-style error (#783): a <c>status</c> that is an integer from 400 to 599 (as a
    /// number or a string) together with a non-empty string <c>message</c>, e.g. GitHub's
    /// <c>{"message":"Not Found","status":"404"}</c>.</item>
    /// </list>
    /// The second shape is kept narrow on purpose, so a resource that merely has
    /// <c>status</c> and <c>message</c> fields (<c>"status":"open"</c>, <c>"status":200</c>) still
    /// reads as data. Returns <c>null</c> when the content is neither shape.
    /// </summary>
    internal static SoftError? TryExtractSoftError(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        var trimmed = content.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] != '{')
            return null;

        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (root.TryGetProperty("error", out var errorEl) && errorEl.ValueKind == JsonValueKind.String)
                return new SoftError(errorEl.GetString() ?? string.Empty, Category: null);

            if (root.TryGetProperty("status", out var statusEl)
                && TryReadHttpErrorStatus(statusEl, out var status)
                && root.TryGetProperty("message", out var messageEl)
                && messageEl.ValueKind == JsonValueKind.String
                && messageEl.GetString() is { } message
                && !string.IsNullOrWhiteSpace(message))
            {
                return new SoftError($"HTTP {status}: {message}", ClassifyHttpStatus(status));
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when <paramref name="statusEl"/> is an integer from 400 to 599, written either as a
    /// JSON number or as a string of digits. Anything else (<c>"open"</c>, <c>404.5</c>,
    /// <c>200</c>) is not an HTTP error status.
    /// </summary>
    private static bool TryReadHttpErrorStatus(JsonElement statusEl, out int status)
    {
        status = 0;
        var parsed = statusEl.ValueKind switch
        {
            JsonValueKind.Number => statusEl.TryGetInt32(out status),
            JsonValueKind.String => int.TryParse(
                statusEl.GetString(),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out status),
            _ => false,
        };
        return parsed && status is >= 400 and <= 599;
    }

    /// <summary>
    /// Maps an HTTP error status to a failure category. Server-side and transient statuses (5xx,
    /// timeout, rate limit) and auth failures are <see cref="FailureCategory.External"/>; a
    /// rejected request (400, 422) is <see cref="FailureCategory.Structural"/>; the rest of 4xx
    /// (404 and the like: the thing asked for isn't there or isn't in the expected state) is
    /// <see cref="FailureCategory.Data"/>.
    /// </summary>
    private static FailureCategory ClassifyHttpStatus(int status) => status switch
    {
        >= 500 => FailureCategory.External,
        401 or 403 or 408 or 429 => FailureCategory.External,
        400 or 422 => FailureCategory.Structural,
        _ => FailureCategory.Data,
    };

    /// <summary>
    /// Resolves the executor for <paramref name="toolName"/> from the registry,
    /// briefly waiting for MCP management tools to register if they are absent.
    /// Returns the executor as soon as it is available, or <c>null</c> if it never
    /// appears within <see cref="WispOptions.McpReadinessWait"/>. Non-MCP tools (and
    /// any tool when the wait is disabled) resolve in a single lookup with no delay.
    /// </summary>
    private async Task<IToolExecutor?> ResolveExecutorWithReadinessAsync(string toolName, CancellationToken ct)
    {
        var executor = toolRegistry.GetExecutor(toolName)
            // #922: a saved wisp may still name a renamed tool by its old name (one release).
            ?? (ToolNameAliases.NewName(toolName) is { } newName ? toolRegistry.GetExecutor(newName) : null);
        if (executor is not null)
            return executor;

        if (options.McpReadinessWait <= TimeSpan.Zero || !McpManagementToolNames.Contains(toolName))
            return null;

        var waitSw = Stopwatch.StartNew();
        var logged = false;
        while (waitSw.Elapsed < options.McpReadinessWait)
        {
            await Task.Delay(McpReadinessPollInterval, ct);
            executor = toolRegistry.GetExecutor(toolName);
            if (executor is not null)
            {
                logger.LogInformation(
                    "MCP management tool '{Tool}' became available after waiting {Elapsed}ms for the bridge index",
                    toolName, (int)waitSw.ElapsedMilliseconds);
                return executor;
            }
            if (!logged)
            {
                logger.LogInformation(
                    "Waiting up to {Wait} for MCP management tool '{Tool}' to register (bridge index not yet received)",
                    options.McpReadinessWait, toolName);
                logged = true;
            }
        }

        return null;
    }

    /// <summary>
    /// Classifies a tool error response into a failure category.
    /// </summary>
    private static FailureCategory ClassifyToolError(string? errorContent)
    {
        if (string.IsNullOrEmpty(errorContent))
            return FailureCategory.External;

        // Structural: tool/param validation errors
        if (errorContent.Contains("Missing required parameter", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("is required", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("required parameter", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("was not provided", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("not registered", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("Unknown tool", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("invalid", StringComparison.OrdinalIgnoreCase))
            return FailureCategory.Structural;

        // External: transient/network errors
        if (errorContent.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("503", StringComparison.Ordinal)
            || errorContent.Contains("429", StringComparison.Ordinal))
            return FailureCategory.External;

        // Data: format/schema mismatches
        if (errorContent.Contains("unexpected format", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("empty result", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("parse", StringComparison.OrdinalIgnoreCase)
            || errorContent.Contains("schema", StringComparison.OrdinalIgnoreCase))
            return FailureCategory.Data;

        return FailureCategory.External;
    }

    /// <summary>
    /// Delegates to <see cref="IMcpPreflightRecovery"/> to silently resolve any
    /// missing required fields it can (environmental defaults like timeZone or
    /// current time) and to build an enriched-error context for the rest. Returns
    /// (filledStep, unresolved, enrichedContext): <c>filledStep</c> is non-null
    /// only when at least one field was filled and is a copy of <paramref name="step"/>
    /// with the resolved fields merged into its params; <c>unresolved</c> is the
    /// subset of input fields that no provider could supply; <c>enrichedContext</c>
    /// is the LLM-ready context string for those unresolved fields (null when the
    /// enricher had nothing to contribute).
    /// </summary>
    private async Task<(WispStep? FilledStep, IReadOnlyList<string> Unresolved, string? EnrichedContext)>
        TryFillPreflightDefaultsAsync(
            WispStep step,
            IReadOnlyList<string> missingFields,
            string? parentSessionId,
            CancellationToken ct)
    {
        if (preflightRecovery is null || string.IsNullOrEmpty(step.Server) || string.IsNullOrEmpty(step.Tool))
            return (null, missingFields, null);

        var existingArgs = ParseExistingArgs(step.ResolvedParams);

        PreflightRecoveryResult result;
        try
        {
            result = await preflightRecovery.TryRecoverAsync(
                step.Server!, step.Tool!, missingFields, existingArgs, parentSessionId, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Wisp pre-flight recovery threw for {Server}/{Tool}; falling back to LLM auto-correction",
                step.Server, step.Tool);
            return (null, missingFields, null);
        }

        if (result.FilledDefaults.Count == 0)
            return (null, result.UnresolvedFields, result.EnrichedErrorContext);

        // Merge filled defaults into the step's params and rebuild the JsonElement.
        var merged = new Dictionary<string, object?>(existingArgs);
        foreach (var (key, value) in result.FilledDefaults)
            merged[key] = value;

        JsonElement mergedParams;
        try
        {
            mergedParams = JsonSerializer.SerializeToElement(merged);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to serialise merged params after pre-flight fill for {Server}/{Tool}",
                step.Server, step.Tool);
            return (null, result.UnresolvedFields, result.EnrichedErrorContext);
        }

        var filledStep = step with { Params = mergedParams, Input = null, Arguments = null };
        return (filledStep, result.UnresolvedFields, result.EnrichedErrorContext);
    }

    private static Dictionary<string, object?> ParseExistingArgs(JsonElement? paramsEl)
    {
        if (paramsEl is null || paramsEl.Value.ValueKind != JsonValueKind.Object)
            return new(StringComparer.Ordinal);

        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in paramsEl.Value.EnumerateObject())
            dict[p.Name] = p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString(),
                JsonValueKind.Number => p.Value.TryGetInt64(out var l) ? l : p.Value.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => (object?)p.Value.Clone()
            };
        return dict;
    }

    /// <summary>
    /// Single-shot focused LLM call that rewrites the failing step's <c>params</c>
    /// to match the tool's schema. No tools available, narrow prompt, cheap tier.
    /// Returns a new <see cref="WispStep"/> with corrected params on success, or
    /// <c>null</c> if the correction attempt was skipped (no llm client wired up),
    /// threw, or produced something we couldn't parse as a JSON object.
    /// <paramref name="enrichedContext"/>, when supplied by <see cref="IMcpPreflightRecovery"/>,
    /// is appended to the prompt and carries the same schema/description/session-history
    /// hints that <see cref="Recovery"/>'s post-flight enricher would have surfaced.
    /// The caller re-validates — we don't trust this output blindly.
    /// </summary>
    private async Task<WispStep?> TryAutoCorrectMcpParamsAsync(
        WispStep step, WispStepError error, string? enrichedContext, CancellationToken ct)
    {
        if (llmClient is null)
            return null;

        var currentParams = step.ResolvedParams?.GetRawText() ?? "{}";

        // Guard against pure invention: if the step has no params AND no enriched
        // context naming candidate values, the LLM has nothing honest to draw on.
        // It will reliably ignore the NO_CORRECTION instruction and fabricate a
        // schema-clean but semantically empty value (e.g. {"query":"*"} or
        // {"query":""} for a search tool). Decline up-front so the original
        // validation error bubbles to the wisp caller, who can fix the dispatch.
        if (IsEffectivelyEmptyParams(currentParams) && string.IsNullOrWhiteSpace(enrichedContext))
        {
            logger.LogInformation(
                "Wisp {StepId}: auto-correction skipped (no params and no enriched context to draw from) for {Server}/{Tool}",
                step.Id, step.Server, step.Tool);
            return null;
        }

        var contextSection = string.IsNullOrEmpty(enrichedContext)
            ? ""
            : $"Recovery context (schema, tool-description hints, recent session calls):\n{enrichedContext}\n\n";

        var prompt =
            $"A wisp step's `params` failed schema validation. " +
            $"Rewrite the params to match the tool's schema.\n\n" +
            $"Tool: {step.Server}/{step.Tool}\n\n" +
            $"Current params:\n{currentParams}\n\n" +
            $"Validation error (includes the expected schema):\n{error.Message}\n\n" +
            contextSection +
            "Use ONLY values already present in the current params or values you can " +
            "reasonably derive from the recovery context above (e.g. an emailId visible " +
            "in a recent search_emails result listed in the context).\n" +
            "- If a required field matches a current param's meaning under a different " +
            "name (e.g. current `startDate` → schema `timeMin`, same value), remap it.\n" +
            "- If a required field has NO semantic match in the current params and the " +
            "recovery context does not name a value to use, do NOT invent one. Respond " +
            $"with exactly the word {NoCorrectionSentinel} and nothing else. The caller " +
            "will surface the validation error so it can fetch the missing information " +
            "itself.\n\n" +
            "Return ONLY a single JSON object (corrected params) or the exact string " +
            $"{NoCorrectionSentinel}. No code fences, no commentary, no prose.";

        try
        {
            var response = await llmClient.GetResponseAsync(
                [new ChatMessage(ChatRole.User, prompt)],
                ModelTier.Low,
                options: null,
                cancellationToken: ct);

            var text = StripCodeFences(response.Text?.Trim() ?? "");
            if (string.IsNullOrEmpty(text))
                return null;

            // LLM declined to correct — it couldn't fill a required field honestly.
            // Surface the original validation error to the caller instead.
            if (text.Equals(NoCorrectionSentinel, StringComparison.Ordinal))
            {
                logger.LogInformation(
                    "Wisp {StepId}: auto-correction declined (NO_CORRECTION) — bubbling validation error",
                    step.Id);
                return null;
            }

            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            // Clone the element so it outlives the JsonDocument's dispose
            var corrected = JsonDocument.Parse(doc.RootElement.GetRawText()).RootElement;
            return step with { Params = corrected, Input = null, Arguments = null };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Wisp auto-correction attempt failed for step {StepId} on {Server}/{Tool}",
                step.Id, step.Server, step.Tool);
            return null;
        }
    }

    /// <summary>
    /// Returns true when the params JSON is missing, empty, or an empty object —
    /// in any of those cases the auto-corrector has no source data to remap from.
    /// </summary>
    internal static bool IsEffectivelyEmptyParams(string? paramsJson)
    {
        if (string.IsNullOrWhiteSpace(paramsJson)) return true;
        try
        {
            using var doc = JsonDocument.Parse(paramsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            // Empty object → no fields to draw from.
            using var e = doc.RootElement.EnumerateObject();
            return !e.MoveNext();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Strips optional ```json / ``` fences an LLM may emit around a JSON payload.
    /// </summary>
    private static string StripCodeFences(string text)
    {
        if (text.StartsWith("```"))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline > 0)
                text = text[(firstNewline + 1)..];
            if (text.EndsWith("```"))
                text = text[..^3];
            text = text.Trim();
        }
        return text;
    }
}

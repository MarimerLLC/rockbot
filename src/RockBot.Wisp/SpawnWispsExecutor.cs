using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Wisp;

/// <summary>
/// Tool executor for <c>spawn_wisps</c>. Accepts an array of wisp definitions,
/// executes them concurrently (up to <see cref="WispOptions.MaxConcurrentWisps"/>),
/// and returns a batch result with per-wisp success/failure.
/// Always writes a batch summary to working memory for downstream consumption.
/// </summary>
internal sealed class SpawnWispsExecutor(
    WispExecutor wispExecutor,
    IWispExecutionLog? executionLog,
    IFeedbackStore? feedbackStore,
    IWorkingMemory workingMemory,
    WispOptions options,
    ILogger<SpawnWispsExecutor> logger,
    WispDispatchCircuitBreaker? circuitBreaker = null,
    ISkillStore? skillStore = null,
    ISkillUsageStore? skillUsageStore = null,
    IMcpToolDirectory? mcpToolDirectory = null,
    WispActivityReporter? activity = null) : IToolExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    /// <summary>How many of the wisps' calls are reported on the <c>spawn_wisps</c> call (#686).</summary>
    internal const int MaxReportedNestedCalls = 50;

    /// <summary>What counts as a change (#884): the wisp executor's classifier.</summary>
    internal ToolEffectClassifier ToolEffects => wispExecutor.ToolEffects;

    public async Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
    {
        // Captured before any wisp runs: an LLM step's own loop binds holders for its calls.
        var outcome = ToolCallOutcomeContext.Value;

        Dictionary<string, JsonElement> args;
        try
        {
            args = string.IsNullOrWhiteSpace(request.Arguments)
                ? []
                : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(request.Arguments) ?? [];
        }
        catch
        {
            return Error(request, "Invalid arguments JSON");
        }

        var usedSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var savedFrom = new List<string?>();

        // #949: 'retry_of' — the run this one retries — belongs to the run, not the pipeline: it is
        // taken out before a saved-wisp reference beside it is checked for unknown properties, and
        // before the definition is hashed, so the link never changes what the wisp hashes to.
        string?[] retryOfs = [];
        if (args.TryGetValue("definitions", out var rawDefinitions))
        {
            var (stripped, extracted, retryError) = ExtractRetryOf(rawDefinitions);
            if (retryError is not null)
                return Error(request, retryError);
            retryOfs = extracted;
            args["definitions"] = stripped;
        }

        // #899: a definition that names a saved wisp ("wisp": "<skill>/<resource>") is replaced by
        // that saved definition, with the given inputs laid over its own.
        if (args.TryGetValue("definitions", out var definitionsRaw))
        {
            var (resolved, referenceError) = await SavedWispReferences.ResolveAsync(
                definitionsRaw, skillStore, usedSkills, savedFrom);
            if (referenceError is not null)
                return Error(request, referenceError);
            args["definitions"] = resolved;
        }

        // Parse the definitions array
        var definitions = ParseDefinitions(args, out var parseError);
        if (definitions is null)
            return Error(request, parseError!);

        if (definitions.Count == 0)
            return Error(request, "definitions array must contain at least one wisp definition");

        // Only once the call is going to run: a call refused above used no skill.
        await RecordSkillUseAsync(usedSkills, request.SessionId);

        // Generate batch ID
        var batchId = $"batch-{Guid.NewGuid():N}"[..18];
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // Execute all wisps concurrently, gated by the configured concurrency limit
        using var semaphore = new SemaphoreSlim(options.MaxConcurrentWisps);
        var tasks = definitions.Select((def, i) => ExecuteOneAsync(def, batchId, request.SessionId, semaphore, ct,
            savedFrom: savedFrom.Count == definitions.Count ? savedFrom[i] : null,
            retryOf: retryOfs.Length == definitions.Count ? retryOfs[i] : null)).ToList();
        var results = await Task.WhenAll(tasks);

        stopwatch.Stop();

        var batchResult = new WispBatchResult
        {
            BatchId = batchId,
            Results = results,
            TotalDuration = stopwatch.Elapsed
        };

        // Write batch summary to working memory
        await WriteBatchSummaryAsync(batchResult, ct);

        // #686: the result stays a non-error, so the model does not re-run wisps that worked, but
        // the call itself is recorded as failed when any wisp failed, together with the calls the
        // wisps made, for the ledger, the tool-call log and the completion evaluator.
        ReportOutcome(outcome, batchResult, ToolEffects);

        // Format response
        var content = FormatBatchResult(batchResult, ToolEffects);

        return new ToolInvokeResponse
        {
            ToolCallId = request.ToolCallId,
            ToolName = request.ToolName,
            Content = content,
            IsError = false
        };
    }

    // A run by reference never goes through get_skill, which is what normally records that a
    // skill was used. Recorded here the same way, so usage-based passes still see the skill.
    private async Task RecordSkillUseAsync(IReadOnlyCollection<string> skills, string? sessionId)
    {
        foreach (var name in skills)
        {
            try
            {
                // LastUsedAt is what the dream reads as a skill's last activity.
                if (skillStore is not null)
                    await skillStore.TouchLastUsedAsync(name, DateTimeOffset.UtcNow);

                if (skillUsageStore is not null && !string.IsNullOrEmpty(sessionId))
                {
                    await skillUsageStore.AppendAsync(new SkillInvocationEvent(
                        Id: Guid.NewGuid().ToString("N")[..12],
                        SkillName: name,
                        SessionId: sessionId,
                        Timestamp: DateTimeOffset.UtcNow));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not record use of skill '{Skill}' for a saved wisp", name);
            }
        }
    }

    // Whether a Wisp resource already on the skill has this shape. A wisp saved with save_skill
    // carries no DefinitionHash, so its body is what says it is the same wisp.
    private async Task<bool> HasSavedWispOfShapeAsync(Skill skill, string shapeHash)
    {
        var wisps = (skill.Manifest ?? []).Where(r => r.Type == SkillResourceType.Wisp).ToList();

        // Every hash first: a match there costs no file read.
        if (wisps.Any(r => string.Equals(r.DefinitionHash, shapeHash, StringComparison.OrdinalIgnoreCase)))
            return true;

        foreach (var entry in wisps)
        {
            var body = await skillStore!.GetResourceAsync(skill.Name, entry.Filename);
            if (string.IsNullOrWhiteSpace(body) || ParseDefinition(body, out _) is not { } saved)
                continue;
            saved = McpStepResolver.CanonicalizeShorthand(saved, mcpToolDirectory);
            if (string.Equals(ComputeShapeHash(saved), shapeHash, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Runs one saved wisp outside an LLM turn (#848), through the same path as a
    /// <c>spawn_wisps</c> call: shorthand canonicalized, circuit breaker checked, run logged.
    /// </summary>
    internal async Task<WispExecutionResult> ExecuteSavedAsync(
        WispDefinition definition, string? sessionId, CancellationToken ct,
        string? savedFrom = null, WispStartedBy? startedBy = null)
    {
        var batchId = $"batch-{Guid.NewGuid():N}"[..18];
        using var semaphore = new SemaphoreSlim(1);
        return await ExecuteOneAsync(definition, batchId, sessionId, semaphore, ct, savedFrom, startedBy);
    }

    /// <summary>
    /// What started a run in <paramref name="sessionId"/> (#933), from the session's namespace:
    /// <c>session/…</c> is the user's turn, <c>patrol/{name}</c> a schedule, <c>subagent/{id}</c>
    /// and <c>worker/{id}</c> those runs, anything else other agent work.
    /// </summary>
    internal static WispStartedBy StartedByFor(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
            return new WispStartedBy(WispStartedBy.Agent);

        if (WellKnownSessions.ScheduleName(sessionId) is { } schedule)
            return new WispStartedBy(WispStartedBy.Schedule, schedule);

        var raw = RockBot.UserProxy.SessionIdForms.Raw(sessionId);
        if (TryRunId(raw, "subagent/", out var subagent))
            return new WispStartedBy(WispStartedBy.Subagent, subagent);
        if (TryRunId(raw, "worker/", out var worker))
            return new WispStartedBy(WispStartedBy.Worker, worker);
        // A conversation's turns (the user's message, and the results and answers that continue it)
        // run in its working-memory form, session/{id}.
        if (sessionId.StartsWith(RockBot.UserProxy.SessionIdForms.NamespacedPrefix, StringComparison.Ordinal))
            return new WispStartedBy(WispStartedBy.User);
        return new WispStartedBy(WispStartedBy.Agent, raw);

        static bool TryRunId(string raw, string prefix, out string id)
        {
            id = raw.Length > prefix.Length && raw.StartsWith(prefix, StringComparison.Ordinal)
                ? raw[prefix.Length..]
                : "";
            return id.Length > 0;
        }
    }

    /// <summary>Parses one wisp definition from <paramref name="json"/> (an object, or a one-element array).</summary>
    internal static WispDefinition? ParseDefinition(string json, out string? error)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var defs = ParseDefinitions(
                new Dictionary<string, JsonElement> { ["definitions"] = doc.RootElement.Clone() }, out error);
            if (defs is null)
                return null;
            if (defs.Count != 1)
            {
                error = $"Expected one wisp definition, found {defs.Count}";
                return null;
            }
            return defs[0];
        }
        catch (JsonException ex)
        {
            error = $"Invalid wisp JSON: {ex.Message}";
            return null;
        }
    }

    private async Task<WispExecutionResult> ExecuteOneAsync(
        WispDefinition definition,
        string batchId,
        string? sessionId,
        SemaphoreSlim semaphore,
        CancellationToken ct,
        string? savedFrom = null,
        WispStartedBy? startedBy = null,
        string? retryOf = null)
    {
        await semaphore.WaitAsync(ct);
        try
        {
            var wispId = $"wisp-{Guid.NewGuid():N}"[..16];

            // Typed-name shorthand becomes server + tool before hashing, so the definition hash,
            // shape hash and stored body don't depend on which form the author wrote (#647).
            definition = McpStepResolver.CanonicalizeShorthand(definition, mcpToolDirectory);
            var defJson = JsonSerializer.Serialize(definition, JsonOptions);
            var defHash = ComputeDefinitionHash(defJson);
            var shapeHash = ComputeShapeHash(definition);

            // Circuit breaker: refuse to run a wisp whose exact definition has been
            // dispatched too many times in the recent window. This is the only guard
            // that spans agent-loop invocations / scheduled re-fires / message loops —
            // the per-loop repetitive-call detector cannot see across them. A tripped
            // dispatch does NO work (no LLM, no tool calls) and is NOT written to the
            // execution log, so a runaway collapses into a cheap, self-limiting error
            // instead of an unbounded spin. The refusal message is intentionally stable
            // (no counts/ids) so the agent-loop's repetitive-result detector also sees
            // it as identical and nudges the model off the loop.
            if (circuitBreaker is not null)
            {
                var decision = circuitBreaker.Admit(defHash);
                if (!decision.Allowed)
                {
                    logger.LogWarning(
                        "Wisp dispatch circuit breaker tripped for definition {DefHash} ('{Description}'): " +
                        "{Count} dispatches within {WindowMinutes:F0}m (limit {Limit}). Refusing to run; session={Session}.",
                        defHash, definition.Description, decision.Count, decision.Window.TotalMinutes,
                        options.DispatchCircuitBreakerMaxPerWindow, sessionId ?? "(none)");
                    WispDiagnostics.RecordCircuitBreakerTrip();
                    return BuildCircuitBreakerResult(wispId, definition);
                }
            }

            startedBy ??= StartedByFor(sessionId);

            // #933: the UI sees the wisp run, step by step, once it has run for a second.
            // #949: the run it retries, when the call linked one.
            var run = activity?.Begin(definition, wispId, batchId, savedFrom, startedBy, retryOf);
            WispExecutionResult result;
            // #948: owned by the caller, so a run that throws still reports the input rounds
            // its agents asked for — the count the finished result would have carried.
            var inputRounds = new WispInputRoundTally();
            // #933: the wisp's own LLM requests are counted, and charged to the caller's workload;
            // the bookkeeping after it (logging, promotion) is not the wisp's.
            var cost = WispCostContext.Begin(sessionId);
            try
            {
                try
                {
                    using (run?.Scope())
                        result = await wispExecutor.ExecuteAsync(definition, wispId, parentSessionId: sessionId, ct, inputRounds);
                }
                finally
                {
                    // Closed whether the wisp returned or threw: nothing after it is the wisp's.
                    cost.Dispose();
                }
            }
            catch (Exception ex) when (run is not null)
            {
                await run.FinishAsync(new WispExecutionResult
                {
                    WispId = wispId,
                    IsSuccess = false,
                    StepResults = [],
                    Duration = run.Elapsed,
                    Definition = definition,
                    // #948: a failed or cancelled run keeps the rounds counted before it threw.
                    InputRounds = inputRounds.Count,
                }, ex is OperationCanceledException ? "cancelled" : ex.Message,
                    // A cancelled run (preemption, shutdown) mustn't wait on the bus.
                    wait: ex is not OperationCanceledException);
                throw;
            }
            // #949: the link to the run this one retries, settled before the end is reported so the
            // end event and the record carry the same id: the caller's retry_of, or, for a success
            // that named none, the recent failure of the same definition in the session. A failed
            // run keeps only a link the caller gave it — a retry that failed again is still a retry
            // of it — and infers nothing.
            string? retryLink = retryOf;
            WispExecutionRecord? priorFailure = null;
            if (retryLink is null && result.IsSuccess && executionLog is not null)
            {
                try
                {
                    priorFailure = await executionLog.FindRecentFailureAsync(defHash, sessionId, ct);
                    if (priorFailure is not null)
                    {
                        retryLink = priorFailure.WispId;
                        logger.LogInformation(
                            "Wisp {WispId} detected as successful retry of failed wisp {PriorWispId}",
                            result.WispId, priorFailure.WispId);
                    }
                }
                catch (Exception ex)
                {
                    // #949: the link is a courtesy, not a gate. A log read that fails — or a call
                    // cancelled after the wisp finished — must not keep the finished run from
                    // reporting its end and leaving the reporter's list.
                    logger.LogWarning(ex, "Could not infer the run {WispId} retries", result.WispId);
                }
            }

            if (run is not null)
                await run.FinishAsync(result, retryOf: retryLink);

            // Log execution (fire-and-forget, don't block the batch)
            _ = LogExecutionAsync(result, defHash, shapeHash, defJson, batchId, sessionId, ct, savedFrom, startedBy,
                cost.Collector, retryLink, priorFailure);

            return result;
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <summary>The run's LLM steps that ran (#933), not counting those a guard or skip_to passed over.</summary>
    internal static int LlmStepsRun(WispExecutionResult result)
    {
        var llm = result.Definition.Steps.Where(s => s.Mode == StepMode.Llm)
            .Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return result.StepResults.Count(r => llm.Contains(r.StepId) && !r.WasSkipped);
    }

    /// <summary>
    /// Maximum byte size of a step-definition body retained on a successful
    /// wisp execution record. Bodies larger than this are dropped (with a
    /// diagnostic flag) so the JSONL log does not bloat from oversize runs.
    /// </summary>
    internal const int DefinitionBodyMaxBytes = 8 * 1024;

    private async Task LogExecutionAsync(
        WispExecutionResult result, string defHash, string shapeHash, string defJson,
        string batchId, string? sessionId, CancellationToken ct, string? savedFrom = null,
        WispStartedBy? startedBy = null, WispCostContext.Collector? cost = null,
        string? retryOf = null, WispExecutionRecord? priorFailure = null)
    {
        if (executionLog is null)
            return;

        try
        {
            // #949: retryOf and priorFailure are what ExecuteOneAsync settled before the end was
            // reported: the caller's retry_of, or the recent failure of the same definition it
            // inferred for a success. A prior failure found means the link was inferred; one the
            // caller gave leaves priorFailure null.
            if (result.IsSuccess && retryOf is not null && feedbackStore is not null)
            {
                var detail = JsonSerializer.Serialize(new
                {
                    priorWispId = retryOf,
                    correctedWispId = result.WispId,
                    linkedByCaller = priorFailure is null,
                    priorFailureCategory = priorFailure?.FailureCategory,
                    priorErrorMessage = priorFailure?.ErrorMessage,
                    priorFailedStep = priorFailure?.FailedStepId,
                    description = result.Definition.Description
                }, JsonOptions);

                await feedbackStore.AppendAsync(new FeedbackEntry(
                    Id: $"wisp-correction-{result.WispId}",
                    SessionId: sessionId ?? "unknown",
                    SignalType: FeedbackSignalType.WispCorrection,
                    Summary: $"Wisp retry succeeded: '{result.Definition.Description}' " +
                             (priorFailure is null
                                 ? $"(linked retry of {retryOf})"
                                 : $"(prior failure: {priorFailure.FailureCategory} at step {priorFailure.FailedStepId})"),
                    Detail: detail,
                    Timestamp: DateTimeOffset.UtcNow), ct);
            }

            // Retain the JSON step body only on successful runs, and only if it
            // fits the cap. Failed runs leave Body=null (failure context lives on
            // FailureCategory/ErrorMessage). Oversize successes set the diagnostic flag
            // so the dream pass treats them as ineligible for promotion.
            string? definitionBody = null;
            bool bodyOmittedTooLarge = false;
            if (result.IsSuccess)
            {
                if (Encoding.UTF8.GetByteCount(defJson) <= DefinitionBodyMaxBytes)
                    definitionBody = defJson;
                else
                    bodyOmittedTooLarge = true;
            }

            var failedStep = result.FailedStep;
            var record = new WispExecutionRecord
            {
                WispId = result.WispId,
                Description = result.Definition.Description,
                DefinitionHash = defHash,
                ShapeHash = shapeHash,
                Succeeded = result.IsSuccess,
                StepCount = result.Definition.Steps.Count,
                StepsCompleted = result.StepResults.Count(s => s.IsSuccess || s.WasSkipped),
                FailedStepId = failedStep?.StepId,
                FailedStepIndex = failedStep?.StepIndex,
                FailureCategory = failedStep?.Error?.Category.ToString(),
                ErrorMessage = failedStep?.Error?.Message,
                FailedToolName = failedStep?.Error?.ToolName,
                DurationMs = (int)result.Duration.TotalMilliseconds,
                Timestamp = DateTimeOffset.UtcNow,
                SessionId = sessionId,
                RetryOf = retryOf,
                BatchId = batchId,
                DefinitionBody = definitionBody,
                BodyOmittedTooLarge = bodyOmittedTooLarge,
                IteratedSteps = SummarizeIteratedSteps(result),
                SavedFrom = savedFrom,
                GuardSkippedSteps = GuardSkippedSteps(result),
                StartedBy = startedBy,
                // #933: what its LLM requests cost, when it made any.
                LlmSteps = cost is { Requests: > 0 } ? LlmStepsRun(result) : null,
                InputTokens = cost is { Requests: > 0 } ? cost.InputTokens : null,
                OutputTokens = cost is { Requests: > 0 } ? cost.OutputTokens : null,
                // A request on an unpriced model makes the cost unknown, not lower.
                CostUsd = cost is { Requests: > 0, UnpricedRequests: 0 } ? cost.CostUsd : null,
                // #948: the input rounds its agents asked for, when any.
                InputRounds = result.InputRounds > 0 ? result.InputRounds : null,
            };

            await executionLog.AppendAsync(record, ct);

            if (result.IsSuccess)
                await TryEagerPromoteAsync(record, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to log wisp execution record for {WispId}", result.WispId);
        }
    }

    /// <summary>
    /// When a schedule wisp succeeds and the same shape has already
    /// succeeded enough times, attach its body to the originating skill as a
    /// provisional <c>Wisp</c> resource. Bypasses the slower dream-pass promotion
    /// path so daily/weekly scheduled work captures a reusable asset after only
    /// a couple of fires.
    ///
    /// Best-effort: any failure logs and returns without disturbing the wisp run.
    /// </summary>
    private async Task TryEagerPromoteAsync(WispExecutionRecord record, CancellationToken ct)
    {
        if (!options.EagerSchedulePromotionEnabled
            || skillStore is null
            || executionLog is null
            || string.IsNullOrEmpty(record.SessionId)
            || string.IsNullOrEmpty(record.ShapeHash)
            || string.IsNullOrEmpty(record.DefinitionBody))
            return;

        if (!record.SessionId.StartsWith(options.ScheduleSessionPrefix, StringComparison.OrdinalIgnoreCase))
            return;

        // Run by reference (#899): already a saved resource, and the session's latest skill
        // invocation need not be the skill it came from.
        if (!string.IsNullOrEmpty(record.SavedFrom))
            return;

        try
        {
            // Count prior successful runs of this shape (including the one just
            // appended). The 30-day window matches the dream-pass horizon. A by-hash
            // query, not a capped QueryRecentAsync: that returns the oldest N records,
            // so a busy log would drop this shape's newest runs (#791).
            var recent = await executionLog.QueryByHashAsync(
                record.ShapeHash, DateTimeOffset.UtcNow.AddDays(-30), ct);
            var sameShape = recent
                .Where(r => r.Succeeded && string.Equals(r.ShapeHash, record.ShapeHash, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var threshold = Math.Max(1, options.EagerSchedulePromotionThreshold);
            if (sameShape.Count < threshold)
                return;

            // Resolve invoking skill the same way the dream pass does — most recent
            // skill invocation in the session that precedes the wisp run.
            var invokingSkill = await ResolveInvokingSkillAsync(record, ct);
            if (string.IsNullOrEmpty(invokingSkill))
                return;

            // Don't re-attach if the same shape is already on the skill.
            var skill = await skillStore.GetAsync(invokingSkill);
            if (skill is null)
                return;
            if (await HasSavedWispOfShapeAsync(skill, record.ShapeHash))
                return;

            var filename = $"eager-{record.ShapeHash[..Math.Min(8, record.ShapeHash.Length)]}.json";
            var description = $"Pattern from schedule runs: {record.Description}";
            var entry = new SkillResource(
                Filename: filename,
                Type: SkillResourceType.Wisp,
                Description: description,
                Provisional: true,
                CreatedAt: DateTimeOffset.UtcNow,
                VerifyHint: $"Repeats shape {record.ShapeHash} from the schedule run session {record.SessionId}",
                DefinitionHash: record.ShapeHash);
            // The MCP tools it was proven against, so a later change to one flags it (#647).
            var fingerprints = WispToolFingerprints.Capture(record.DefinitionBody, mcpToolDirectory);
            entry = entry with { ToolFingerprints = fingerprints };
            var input = new SkillResourceInput(
                filename, SkillResourceType.Wisp, description, record.DefinitionBody!,
                Provisional: true, ToolFingerprints: fingerprints);

            var attached = await skillStore.AttachResourceAsync(invokingSkill, input, entry);
            if (attached)
            {
                logger.LogInformation(
                    "Eager promotion attached '{Filename}' to skill '{Skill}' (shape={Shape}, successes={Count}, session={Session})",
                    filename, invokingSkill, record.ShapeHash, sameShape.Count, record.SessionId);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Eager promotion failed for wisp {WispId} (session={Session})",
                record.WispId, record.SessionId);
        }
    }

    private async Task<string?> ResolveInvokingSkillAsync(WispExecutionRecord record, CancellationToken ct)
    {
        if (skillUsageStore is null || skillStore is null || string.IsNullOrEmpty(record.SessionId))
            return null;

        var events = await skillUsageStore.GetBySessionAsync(record.SessionId!, ct);
        if (events.Count == 0)
            return null;

        var existingNames = (await skillStore.ListAsync())
            .Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return events
            .Where(e => e.Timestamp <= record.Timestamp && existingNames.Contains(e.SkillName))
            .OrderByDescending(e => e.Timestamp)
            .Select(e => e.SkillName)
            .FirstOrDefault();
    }

    private async Task WriteBatchSummaryAsync(WispBatchResult batch, CancellationToken ct)
    {
        try
        {
            var summary = new
            {
                batchId = batch.BatchId,
                total = batch.TotalCount,
                succeeded = batch.SucceededCount,
                failed = batch.FailedCount,
                durationMs = (int)batch.TotalDuration.TotalMilliseconds,
                wisps = batch.Results.Select(r =>
                {
                    // Include the last successful step's output (typically the summary/final result)
                    var lastOutput = r.StepResults
                        .LastOrDefault(s => s.IsSuccess && s.Content is not null)?.Content;

                    return new
                    {
                        wispId = r.WispId,
                        description = r.Definition.Description,
                        succeeded = r.IsSuccess,
                        durationMs = (int)r.Duration.TotalMilliseconds,
                        stepsCompleted = r.StepResults.Count(s => s.IsSuccess || s.WasSkipped),
                        stepCount = r.Definition.Steps.Count,
                        // #899: counted under stepsCompleted, but their work did not run.
                        skippedByWhen = GuardSkippedSteps(r),
                        // #899: where steps saved their output, by step id.
                        saved = SavedKeys(r),
                        output = lastOutput,
                        error = r.FailedStep is { Error: not null }
                            ? new { category = r.FailedStep.Error.Category.ToString(), message = r.FailedStep.Error.Message }
                            : null
                    };
                }).ToList()
            };

            var json = JsonSerializer.Serialize(summary, JsonOptions);
            var key = $"wisp/batch-{batch.BatchId}/summary";
            await workingMemory.SetAsync(key, json, ttl: TimeSpan.FromMinutes(60), category: "wisp-batch");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write batch summary to working memory for batch {BatchId}", batch.BatchId);
        }
    }

    /// <summary>
    /// Builds the synthetic failed result returned when the circuit breaker refuses a
    /// dispatch. The error message is stable (no counts or ids) so identical refusals
    /// look identical to the agent-loop's repetitive-result detector, which then nudges
    /// the model to stop. Categorised <see cref="FailureCategory.External"/> — the wisp
    /// definition itself isn't malformed; it's being dispatched too aggressively.
    /// </summary>
    private static WispExecutionResult BuildCircuitBreakerResult(string wispId, WispDefinition definition) =>
        new()
        {
            WispId = wispId,
            IsSuccess = false,
            Duration = TimeSpan.Zero,
            Definition = definition,
            StepResults =
            [
                new WispStepResult
                {
                    StepId = "circuit-breaker",
                    StepIndex = 0,
                    IsSuccess = false,
                    Duration = TimeSpan.Zero,
                    Error = new WispStepError
                    {
                        Category = FailureCategory.External,
                        Message = "Circuit breaker: this exact wisp definition has been dispatched too many " +
                                  "times in a short window and is temporarily blocked. Stop re-running it — " +
                                  "fix the underlying problem or take a different approach."
                    }
                }
            ]
        };

    /// <summary>The per-definition property #949 links a run to the run it retries.</summary>
    private const string RetryOfProperty = "retry_of";

    /// <summary>
    /// #949: takes each definition's optional <c>retry_of</c> — the id of the wisp run it retries —
    /// out of the <c>definitions</c> argument before anything else reads it. The property belongs to
    /// the run, not the pipeline: stripped here so a saved-wisp reference beside it is not refused
    /// for an unknown property, and so nothing downstream mistakes it for part of the definition.
    /// </summary>
    /// <returns>
    /// The definitions to resolve and parse, one retry id per definition in order (null where the
    /// definition named none), and the error that stops the call when a <c>retry_of</c> is not a
    /// string. A <c>definitions</c> argument of another shape passes through untouched for
    /// <see cref="ParseDefinitions"/> to report.
    /// </returns>
    internal static (JsonElement Definitions, string?[] RetryOfs, string? Error) ExtractRetryOf(JsonElement definitions)
    {
        definitions = ToolArgumentJson.UnwrapStringified(definitions);
        if (definitions.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            return (definitions, [], null);

        var items = definitions.ValueKind == JsonValueKind.Array
            ? definitions.EnumerateArray().ToList()
            : [definitions];

        var retryOfs = new string?[items.Count];
        List<JsonElement>? stripped = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = ToolArgumentJson.UnwrapStringified(items[i]);
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(RetryOfProperty, out var value))
                continue;

            if (value.ValueKind != JsonValueKind.String)
                return (definitions, [],
                    $"'{RetryOfProperty}' must be the id of the wisp run being retried, as a string (e.g. \"wisp-0123abc\").");

            // A blank id is no link: it reads as if the definition named none — inference
            // included — rather than as an empty link that suppresses it.
            if (value.GetString() is { } text && text.Trim() is { Length: > 0 } trimmed)
                retryOfs[i] = trimmed;

            // Rebuild the item without the property. An item the node model refuses, or cannot
            // rewrite — a duplicate property name, which Parse accepts and the rewrite trips on —
            // keeps its property and is left for the definition parse to handle.
            try
            {
                if (JsonNode.Parse(item.GetRawText()) is JsonObject obj)
                {
                    obj.Remove(RetryOfProperty);
                    stripped ??= [.. items];
                    stripped[i] = JsonSerializer.SerializeToElement(obj);
                }
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                // The item stays as it was; nothing downstream relies on the strip having happened.
            }
        }

        if (stripped is null)
            return (definitions, retryOfs, null);

        return definitions.ValueKind == JsonValueKind.Array
            ? (JsonSerializer.SerializeToElement(stripped), retryOfs, null)
            : (JsonSerializer.SerializeToElement(stripped[0]), retryOfs, null);
    }

    private static IReadOnlyList<WispDefinition>? ParseDefinitions(
        Dictionary<string, JsonElement> args, out string? error)
    {
        if (!args.TryGetValue("definitions", out var defsEl))
        {
            error = "Missing required argument: definitions";
            return null;
        }

        // #782: before a deferred tool's schema is loaded, a model tends to send the array as a
        // JSON string. Read through the quoting rather than cost a round-trip.
        defsEl = ToolArgumentJson.UnwrapStringified(defsEl);

        try
        {
            if (defsEl.ValueKind == JsonValueKind.Array)
            {
                var definitions = new List<WispDefinition>();
                foreach (var item in defsEl.EnumerateArray())
                {
                    var json = item.ValueKind == JsonValueKind.String
                        ? item.GetString()!
                        : item.GetRawText();

                    var def = JsonSerializer.Deserialize<WispDefinition>(json, JsonOptions);
                    if (def is null)
                    {
                        error = "A wisp definition deserialized to null";
                        return null;
                    }

                    if (def.Steps is null or { Count: 0 })
                    {
                        error = $"Wisp definition '{def.Description ?? "(no description)"}' must contain at least one step";
                        return null;
                    }

                    definitions.Add(def);
                }

                error = null;
                return definitions;
            }

            // Single object — wrap in a list for convenience
            if (defsEl.ValueKind == JsonValueKind.Object)
            {
                var json = defsEl.GetRawText();
                var def = JsonSerializer.Deserialize<WispDefinition>(json, JsonOptions);
                if (def is null)
                {
                    error = "Wisp definition deserialized to null";
                    return null;
                }

                if (def.Steps is null or { Count: 0 })
                {
                    error = "Wisp definition must contain at least one step";
                    return null;
                }

                error = null;
                return [def];
            }

            error = defsEl.ValueKind == JsonValueKind.String
                ? "definitions must be an array of wisp definitions, but a string that is not valid JSON was sent. " +
                  "Pass the array itself, not a quoted string."
                : "definitions must be an array of wisp definitions";
            return null;
        }
        catch (JsonException ex)
        {
            error = $"Invalid wisp definition: {ex.Message}";
            return null;
        }
    }

    internal static string ComputeDefinitionHash(string definitionJson)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(definitionJson));
        return Convert.ToHexStringLower(bytes)[..16];
    }

    /// <summary>
    /// Hash the structural shape of a wisp — gateway/server/tool/mode plus the
    /// sorted set of parameter keys per step — while stripping description,
    /// prompt text, and literal parameter values. Two wisps that differ only by
    /// description or by date/accountId values share the same shape hash, so
    /// the success-promotion pass can group repeated patterns that the LLM
    /// authored as cosmetically distinct invocations.
    /// </summary>
    internal static string ComputeShapeHash(WispDefinition definition)
    {
        var canonical = new Shape
        {
            Inputs = WispInputs.Names(definition),
            Steps = definition.Steps.Select(s => new ShapeStep
            {
                Id = s.Id,
                Mode = s.Mode.ToString(),
                Gateway = s.Gateway?.ToString(),
                Server = s.Server,
                Tool = s.Tool,
                Language = s.Language,
                Agent = s.Agent,
                Skill = s.Skill,
                HasPrompt = !string.IsNullOrEmpty(s.Prompt),
                HasMessage = !string.IsNullOrEmpty(s.Message),
                ParamKeys = ExtractParamKeys(s.ResolvedParams),
                MetadataKeys = ExtractParamKeys(s.Metadata),
                HasInputFrom = !string.IsNullOrEmpty(s.InputFrom),
                HasOutputTo = !string.IsNullOrEmpty(s.OutputTo),
                OnFailure = s.OnFailure?.Action.ToString(),
                ForEach = s.ForEach,
                As = s.As,
                MaxItems = s.MaxItems,
                Concurrency = s.Concurrency,
                OnItemFailure = s.OnItemFailure,
                When = s.When is { } when ? JsonSerializer.Serialize(when) : null,
                Value = s.Value is { } value ? JsonSerializer.Serialize(value) : null,
                HasSaveAs = string.IsNullOrEmpty(s.SaveAs) ? null : true,
                Carry = s.Carry is { } carry ? JsonSerializer.Serialize(carry) : null,
                // Group names match without case (WispParallel), so they hash without case too.
                Parallel = string.IsNullOrWhiteSpace(s.Parallel) ? null : s.Parallel.Trim().ToLowerInvariant()
            }).ToList()
        };

        var json = JsonSerializer.Serialize(canonical, JsonOptions);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexStringLower(bytes)[..16];
    }

    /// <summary>
    /// A wisp's shape. With no inputs it serializes as the <c>{ steps }</c> object that preceded
    /// this record did, so existing shape hashes are unchanged. Input names (#899) are structural,
    /// like param keys; their values are not hashed.
    /// </summary>
    private sealed record Shape
    {
        public required IReadOnlyList<ShapeStep> Steps { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? Inputs { get; init; }
    }

    /// <summary>
    /// One step of a wisp's shape. The fields up to <see cref="OnFailure"/> serialize exactly as the
    /// anonymous object that preceded this record did, so existing shape hashes are unchanged. The
    /// for_each fields (#779) are left out when null, so a wisp that doesn't iterate keeps its hash;
    /// the for_each source is structural, like the tool, so it is hashed as written.
    /// </summary>
    private sealed record ShapeStep
    {
        public required string Id { get; init; }
        public required string Mode { get; init; }
        public string? Gateway { get; init; }
        public string? Server { get; init; }
        public string? Tool { get; init; }
        public string? Language { get; init; }
        public string? Agent { get; init; }
        public string? Skill { get; init; }
        public bool HasPrompt { get; init; }
        public bool HasMessage { get; init; }
        public required IReadOnlyList<string> ParamKeys { get; init; }
        public required IReadOnlyList<string> MetadataKeys { get; init; }
        public bool HasInputFrom { get; init; }
        public bool HasOutputTo { get; init; }
        public string? OnFailure { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ForEach { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? As { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxItems { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Concurrency { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? OnItemFailure { get; init; }

        // A guard (#899) is structural, like the for_each source. Hashed re-serialized, so the
        // spacing a model happened to send it with doesn't change the shape.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? When { get; init; }

        // What a Set step computes (#899): its expression is the step, as the tool is for a call.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Value { get; init; }

        // That it saves (#899), like HasOutputTo: the key itself is a value.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? HasSaveAs { get; init; }

        // What a for_each step keeps of each element (#899): it shapes the step's output.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Carry { get; init; }

        // A parallel group (#901) changes how the steps run, so it is structural.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Parallel { get; init; }
    }

    private static IReadOnlyList<string> ExtractParamKeys(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
            return [];

        var keys = new List<string>();
        foreach (var prop in element.Value.EnumerateObject())
            keys.Add(prop.Name);

        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

    /// <summary>
    /// Reports the batch's outcome on the running tool call (#686). The call failed when any wisp
    /// failed, or when any state-changing call inside a wisp failed. The second case covers a wisp
    /// that kept going past a failed write (<c>on_failure: skip_to</c>) and still counts as
    /// succeeded. The wisps' own tool calls are attached either way, so a relay can show which
    /// creates and writes actually happened. When there are more than
    /// <see cref="MaxReportedNestedCalls"/>, the failed and state-changing ones are kept first.
    /// </summary>
    internal static void ReportOutcome(ToolCallOutcome? outcome, WispBatchResult batch,
        ToolEffectClassifier? effects = null)
    {
        if (outcome is null) return;

        effects ??= ToolEffectClassifier.Heuristic;
        var calls = batch.Results.SelectMany(r => r.ToolCalls).ToList();
        var (handledFailedWrites, writes) = CountHandledFailedWrites(batch, effects);
        if (calls.Count > MaxReportedNestedCalls)
        {
            // #763: the evaluator checks claimed counts against per-tool totals, so report them
            // for every call before trimming what is attached.
            outcome.ReportNestedTotals(CompletionEvalTriggers.TallyByTool(calls));
            calls = calls
                .Select((call, index) => (Call: call, Index: index,
                    Rank: !call.Succeeded || effects.IsSideEffecting(call) ? 0 : 1))
                .OrderBy(c => c.Rank).ThenBy(c => c.Index)
                .Take(MaxReportedNestedCalls)
                .OrderBy(c => c.Index)
                .Select(c => c.Call)
                .ToList();
        }
        outcome.AddNested(calls);

        var handledNote = handledFailedWrites > 0
            ? $"; {handledFailedWrites} more state-changing calls failed in steps on_failure skipped past"
            : string.Empty;
        outcome.Report(
            succeeded: batch.FailedCount == 0 && handledFailedWrites == 0,
            detail: batch.FailedCount > 0
                ? $"{batch.FailedCount} of {batch.TotalCount} wisps failed{handledNote}"
                : handledFailedWrites > 0
                    ? $"all {batch.TotalCount} wisps completed, but {handledFailedWrites} of {writes} state-changing calls failed (handled by on_failure)"
                    : $"all {batch.TotalCount} wisps succeeded");
    }

    // The failed state-changing calls of steps that let the wisp carry on past them, and the batch's
    // state-changing calls in all. Those steps are ones whose failure on_failure handled, and
    // for_each steps that succeeded with failed items (on_item_failure: continue, #779). A failure
    // that aborted its wisp already counts as a failed wisp.
    private static (int HandledFailed, int Total) CountHandledFailedWrites(WispBatchResult batch,
        ToolEffectClassifier effects)
    {
        var handled = batch.Results
            .SelectMany(r => r.StepResults.Where(s =>
                s.FailureHandled || (s.IsSuccess && s.ItemOutcome is { Failed: > 0 })))
            .SelectMany(s => s.ToolCalls ?? [])
            .Count(c => !c.Succeeded && effects.IsSideEffecting(c));
        var total = batch.Results.SelectMany(r => r.ToolCalls).Count(effects.IsSideEffecting);
        return (handled, total);
    }

    // The step a failed wisp aborted at (see WispExecutionResult.FailedStep).
    private static WispStepResult? AbortStep(WispExecutionResult result) => result.FailedStep;

    // The parallel group a step result belongs to, found by its position in the definition.
    private static WispParallel.Group? ParallelGroupOf(WispExecutionResult result, WispStepResult step) =>
        step.StepIndex < result.Definition.Steps.Count
        && string.Equals(result.Definition.Steps[step.StepIndex].Id, step.StepId, StringComparison.OrdinalIgnoreCase)
            ? WispParallel.GroupAt(result.Definition, step.StepIndex)
            : null;

    internal static string FormatBatchResult(WispBatchResult batch, ToolEffectClassifier? effects = null)
    {
        effects ??= ToolEffectClassifier.Heuristic;
        var sb = new StringBuilder();

        // #686: say plainly when wisps failed, before the per-wisp lines. A subagent once read a
        // batch with 6 of 7 failed creates as "seven events created and verified".
        if (batch.FailedCount > 0)
        {
            sb.AppendLine(batch.SucceededCount == 0
                ? $"ALL {batch.TotalCount} WISPS FAILED. None of their work completed past the failed step; do not report it as done."
                : $"PARTIAL FAILURE: {batch.FailedCount} of {batch.TotalCount} wisps failed. Their steps after the failure did NOT run; do not report them as done. Report only the work of the wisps marked [ok], and do not re-run those.");
        }
        else if (CountHandledFailedWrites(batch, effects) is { HandledFailed: > 0 } writes)
        {
            // A wisp that skips past a failed write (on_failure) still counts as succeeded.
            sb.AppendLine($"WRITES FAILED: {writes.HandledFailed} of {writes.Total} state-changing calls failed inside wisps that continued past them (on_failure or on_item_failure). Those changes did NOT happen; do not report them as done.");
        }

        sb.AppendLine($"{batch.TotalCount} wisp(s) completed ({batch.SucceededCount} succeeded, {batch.FailedCount} failed, {batch.TotalDuration.TotalSeconds:F1}s total):");
        sb.AppendLine();

        foreach (var result in batch.Results)
        {
            var status = result.IsSuccess ? "ok" : "failed";
            sb.AppendLine($"- `{result.WispId}`: \"{result.Definition.Description}\" [{status}] ({result.Duration.TotalMilliseconds:F0}ms)");

            if (!result.IsSuccess && AbortStep(result) is { Error: { } err } abortStep)
            {
                sb.AppendLine($"  Error ({err.Category}): {err.Message}");
                if (err.ToolName is not null)
                    sb.AppendLine($"  Tool: {err.ToolName}");

                // #686: steps that ran before the failure did take effect. Name them, so the
                // model neither redoes them nor counts the whole wisp as done. Every successful
                // step counts: in a parallel group (#901) members after the failed one ran too.
                var completed = result.StepResults
                    .Where(s => !ReferenceEquals(s, abortStep) && s.IsSuccess && !s.WasSkipped)
                    .Select(s => s.StepId)
                    .ToList();
                sb.AppendLine(completed.Count > 0
                    ? $"  Steps completed before the failure: {string.Join(", ", completed)}; failed at: {abortStep.StepId}"
                    : $"  Failed at the first step run ({abortStep.StepId}); nothing in this wisp completed");

                // #901: the other members of the group that failed too.
                if (ParallelGroupOf(result, abortStep) is { } failedGroup)
                {
                    foreach (var sibling in result.StepResults.Where(s => !ReferenceEquals(s, abortStep)
                                 && failedGroup.Contains(s.StepIndex) && !s.IsSuccess && !s.FailureHandled))
                        sb.AppendLine($"  Step {sibling.StepId} also FAILED in parallel group '{failedGroup.Name}': {sibling.Error?.Message ?? "no error message"}");
                }

                // #912: name what never ran, so nothing after the failure is waited for or
                // reported as attempted.
                if (result.StepsNotRun is { Count: > 0 } notRun)
                    sb.AppendLine($"  Steps not run (the wisp stopped before them): {string.Join(", ", notRun)}");
            }

            // #912: a call RockBot cancelled is not a call that failed or is still pending.
            if (result.CancelledAgentTasks > 0)
                sb.AppendLine($"  RockBot cancelled {result.CancelledAgentTasks} agent call(s) this wisp had dispatched when it stopped. " +
                              "They did not complete and no result will arrive; this was RockBot's action, not a failure of the agent.");

            // #686: a failure on_failure handled leaves the wisp [ok], but that step's work did not
            // happen. Before this, only the last step's output was shown, so a failed create
            // followed by an empty verify read as success.
            foreach (var handled in result.StepResults.Where(s => s.FailureHandled))
                sb.AppendLine($"  Step {handled.StepId} FAILED (handled by on_failure, the wisp continued): {handled.Error?.Message ?? "no error message"}");

            // #779: a for_each step that continued past failed items succeeded, but those items'
            // work did not happen. Name them; the per-item errors are in the step's output.
            foreach (var iterated in result.StepResults.Where(s => s.IsSuccess && s.ItemOutcome is { Failed: > 0 }))
            {
                var items = iterated.ItemOutcome!;
                sb.AppendLine($"  Step {iterated.StepId}: {items.Failed} of {items.Total} items FAILED (on_item_failure: continue), " +
                              $"indices {FormatIndices(items.FailedIndices)}. Their work did NOT happen; the per-item errors are in the step output.");
            }

            // #899: a step its guard skipped did no work, and a wisp that is [ok] says nothing
            // about it otherwise. Name them, so the model doesn't report that work as done.
            var guarded = result.StepResults.Where(s => s.SkipReason == WispCondition.SkippedByWhen).Select(s => s.StepId).ToList();
            if (guarded.Count > 0)
                sb.AppendLine($"  Skipped by 'when' (condition was false, so {(guarded.Count == 1 ? "this step" : "these steps")} did NOT run): {string.Join(", ", guarded)}");

            foreach (var iterated in result.StepResults.Where(s => s.ItemOutcome is { Filtered: > 0 }))
            {
                var items = iterated.ItemOutcome!;
                sb.AppendLine($"  Step {iterated.StepId}: {items.Filtered} of {items.Total} items skipped by 'when'; no call was made for them.");
            }

            // #899: the keys are the point of save_as, so say them. They outlive this wisp.
            foreach (var saved in result.StepResults.Where(s => s.SavedAs is not null))
            {
                sb.Append($"  Step {saved.StepId} saved its output to working memory: `{saved.SavedAs}`");
                // The store made room by dropping these. Whoever saved them needs to hear it.
                if (saved.SaveEvicted is { Count: > 0 } evicted)
                    sb.Append($". To make room, working memory EVICTED: {string.Join(", ", evicted.Select(k => $"`{k}`"))}");
                sb.AppendLine();
            }

            if (result.IsSuccess)
            {
                var lastStep = result.StepResults.LastOrDefault(s => s.IsSuccess && s.Content is not null);
                if (lastStep?.Content is not null)
                {
                    sb.AppendLine($"  Output: {CapIteratedOutput(result.WispId, lastStep)}");
                    // #847: name the key, so filtering this output goes to a worker as input
                    // instead of a worker fetching the same data again.
                    sb.AppendLine($"  Output key: `{OutputKey(result.WispId, lastStep.StepId)}` (to filter it, pass this key to spawn_workers as input_keys; do not fetch the same data again)");
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine($"Batch ID: `{batch.BatchId}`");
        sb.AppendLine($"Batch summary: `wisp/batch-{batch.BatchId}/summary`");

        return sb.ToString().TrimEnd();
    }

    /// <summary>How much of a <c>for_each</c> step's output the batch result shows (#779).</summary>
    internal const int MaxIteratedOutputChars = 4_000;

    // A for_each step's output holds every item's result, so it is capped like prior-step input to
    // an LLM step; the full array stays in working memory.
    private static string CapIteratedOutput(string wispId, WispStepResult step)
    {
        var content = step.Content!;
        if (step.ItemOutcome is null || content.Length <= MaxIteratedOutputChars)
            return content;
        return content[..MaxIteratedOutputChars] +
               $"\n  ... (truncated, {content.Length:N0} chars total; the full result is in working memory at " +
               $"`{OutputKey(wispId, step.StepId)}`)";
    }

    /// <summary>The working-memory key of a wisp step's output (see <c>WispExecutor</c>).</summary>
    internal static string OutputKey(string wispId, string stepId) => $"wisp/{wispId}/{stepId}/output";

    private static string FormatIndices(IReadOnlyList<int> indices, int max = 10) =>
        indices.Count <= max
            ? string.Join(", ", indices)
            : $"{string.Join(", ", indices.Take(max))} and {indices.Count - max} more";

    /// <summary>
    /// The execution-log summary of each <c>for_each</c> step that ran its items (#779), or null
    /// when the wisp had none, so a record for a wisp that doesn't iterate stays as it was.
    /// </summary>
    internal static IReadOnlyList<WispIteratedStepSummary>? SummarizeIteratedSteps(WispExecutionResult result)
    {
        var summaries = result.StepResults
            .Where(s => s.ItemOutcome is not null)
            .Select(s => new WispIteratedStepSummary
            {
                StepId = s.StepId,
                Total = s.ItemOutcome!.Total,
                Succeeded = s.ItemOutcome.Succeeded,
                Failed = s.ItemOutcome.Failed,
                Skipped = s.ItemOutcome.Skipped,
                Filtered = s.ItemOutcome.Filtered,
                FailedIndices = s.ItemOutcome.FailedIndices.Count > 0
                    ? s.ItemOutcome.FailedIndices.Take(WispIteratedStepSummary.MaxFailedIndices).ToList()
                    : null
            })
            .ToList();
        return summaries.Count > 0 ? summaries : null;
    }

    /// <summary>
    /// The ids of the steps a <c>when</c> guard skipped (#899), or null when there were none, so a
    /// record for a wisp without guards stays as it was.
    /// </summary>
    internal static IReadOnlyList<string>? GuardSkippedSteps(WispExecutionResult result)
    {
        var skipped = result.StepResults
            .Where(s => s.SkipReason == WispCondition.SkippedByWhen)
            .Select(s => s.StepId)
            .ToList();
        return skipped.Count > 0 ? skipped : null;
    }

    /// <summary>
    /// The working-memory keys a wisp's steps saved their output under (<c>save_as</c>, #899), by
    /// step id, or null when there were none.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? SavedKeys(WispExecutionResult result)
    {
        var saved = result.StepResults
            .Where(s => s.SavedAs is not null)
            .GroupBy(s => s.StepId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().SavedAs!, StringComparer.OrdinalIgnoreCase);
        return saved.Count > 0 ? saved : null;
    }

    private static ToolInvokeResponse Error(ToolInvokeRequest req, string msg) =>
        new() { ToolCallId = req.ToolCallId, ToolName = req.ToolName, Content = msg, IsError = true };
}

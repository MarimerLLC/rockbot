using System.Text.Json;
using System.Text.RegularExpressions;

namespace RockBot.Wisp;

/// <summary>
/// Parallel groups (#901): consecutive steps with the same <c>parallel</c> name run at the same
/// time, and the step after them starts when all of them have finished. The checks here run
/// before any step does, so a group that can't run as written does no work at all.
/// </summary>
internal static class WispParallel
{
    /// <summary>One group: its name and the positions of its members in the definition.</summary>
    internal readonly record struct Group(string Name, int Start, int Count)
    {
        public int End => Start + Count; // exclusive
        public bool Contains(int index) => index >= Start && index < End;
    }

    /// <summary>The runs of consecutive steps that share a non-blank <c>parallel</c> name.</summary>
    public static IReadOnlyList<Group> Groups(WispDefinition definition)
    {
        var groups = new List<Group>();
        var steps = definition.Steps;
        for (var i = 0; i < steps.Count;)
        {
            if (string.IsNullOrWhiteSpace(steps[i].Parallel))
            {
                i++;
                continue;
            }
            var name = steps[i].Parallel!.Trim();
            var j = i + 1;
            while (j < steps.Count && SameName(steps[j].Parallel, name))
                j++;
            groups.Add(new Group(name, i, j - i));
            i = j;
        }
        return groups;
    }

    /// <summary>The group the step at <paramref name="index"/> belongs to, if any.</summary>
    public static Group? GroupAt(WispDefinition definition, int index)
    {
        foreach (var group in Groups(definition))
        {
            if (group.Contains(index))
                return group;
        }
        return null;
    }

    private static bool SameName(string? candidate, string name) =>
        !string.IsNullOrWhiteSpace(candidate) && string.Equals(candidate.Trim(), name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Checks every <c>parallel</c> group for mistakes that make it unrunnable as written.
    /// </summary>
    /// <returns>Null when the groups are well formed; otherwise a Structural error and its step.</returns>
    public static WispStepError? Validate(WispDefinition definition, out int failedStepIndex)
    {
        failedStepIndex = 0;
        var steps = definition.Steps;

        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].Parallel is { } raw && string.IsNullOrWhiteSpace(raw))
            {
                failedStepIndex = i;
                return Error($"Step '{steps[i].Id}' has a blank 'parallel'. Give the group a name, e.g. \"parallel\": \"gather\", " +
                             "or leave 'parallel' out to run the step on its own.");
            }
        }

        var groups = Groups(definition);
        var seen = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            if (seen.TryGetValue(group.Name, out var first))
            {
                failedStepIndex = group.Start;
                return Error($"Parallel group '{group.Name}' is used by steps that aren't next to each other " +
                             $"('{steps[first.End - 1].Id}' and '{steps[group.Start].Id}' have other steps between them). " +
                             "A group's steps must be consecutive: move them together, or give the second run another name.");
            }
            seen[group.Name] = group;

            if (group.Count < 2)
            {
                failedStepIndex = group.Start;
                return Error($"Parallel group '{group.Name}' has only step '{steps[group.Start].Id}'. A group runs two or more " +
                             "consecutive steps at the same time: give the step next to it the same 'parallel', or leave 'parallel' out.");
            }

            var memberIds = steps.Skip(group.Start).Take(group.Count).Select(s => s.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            for (var m = group.Start; m < group.End; m++)
            {
                var step = steps[m];
                if (MemberProblem(step, group, steps, memberIds) is { } problem)
                {
                    failedStepIndex = m;
                    return Error(problem);
                }
            }

            if (GroupProblem(definition, group, out var at) is { } groupProblem)
            {
                failedStepIndex = at;
                return Error(groupProblem);
            }
        }

        // A jump into the middle of a group would run some members and not others.
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].OnFailure?.SkipTo is not { Length: > 0 } target)
                continue;
            var targetIndex = IndexOf(steps, target);
            if (targetIndex < 0)
                continue;
            foreach (var group in groups)
            {
                if (group.Contains(targetIndex) && targetIndex != group.Start)
                {
                    failedStepIndex = i;
                    return Error($"Step '{steps[i].Id}' has 'on_failure.skip_to' step '{steps[targetIndex].Id}', which is inside parallel " +
                                 $"group '{group.Name}' but not its first step. Skip to '{steps[group.Start].Id}' to run the whole group.");
                }
            }
        }

        return null;
    }

    private static string? MemberProblem(WispStep step, Group group, IReadOnlyList<WispStep> steps, HashSet<string> memberIds)
    {
        if (step.IsIterated)
            return $"Step '{step.Id}' in parallel group '{group.Name}' has 'for_each'. A for_each step already runs its elements " +
                   "at the same time ('concurrency'); take it out of the group.";

        if (step.Mode == StepMode.Direct && step.Gateway == GatewayType.A2A)
            return $"Step '{step.Id}' in parallel group '{group.Name}' is an A2A step. invoke_agent allows one pending agent task " +
                   "per session, so A2A steps can't run beside other steps. Take it out of the group.";

        if (step.OnFailure is not null)
            return $"Step '{step.Id}' in parallel group '{group.Name}' has 'on_failure'. A failed member fails the wisp once the " +
                   "group has finished; take 'on_failure' off, or take the step out of the group.";

        // Reading a sibling's result: the sibling is still running.
        var texts = new[]
        {
            step.Params?.GetRawText(), step.Input?.GetRawText(), step.Arguments?.GetRawText(), step.Metadata?.GetRawText(),
            step.Message, step.InputFrom, step.Prompt, step.Value?.GetRawText(), step.When?.GetRawText()
        };
        foreach (var text in texts)
        {
            foreach (Match reference in WispCondition.StepReferencePattern().Matches(text ?? ""))
            {
                var id = reference.Groups["step"].Value;
                if (IsSibling(id, step, memberIds))
                    return ReadsSibling(step, CanonicalId(steps, id), group);
            }
        }

        foreach (var ran in RanTargets(step.When).Concat(RanTargets(step.Value)))
        {
            if (IsSibling(ran, step, memberIds))
                return ReadsSibling(step, CanonicalId(steps, ran), group);
        }

        if (!string.IsNullOrWhiteSpace(step.InputFrom))
        {
            foreach (var other in steps.Where(s => memberIds.Contains(s.Id) && !ReferenceEquals(s, step)))
            {
                if (!string.IsNullOrEmpty(other.OutputTo)
                    && string.Equals(other.OutputTo, step.InputFrom, StringComparison.OrdinalIgnoreCase))
                    return ReadsSibling(step, other.Id, group);
            }
        }

        return null;
    }

    /// <summary>Problems between members: what two of them would do to each other running at once.</summary>
    private static string? GroupProblem(WispDefinition definition, Group group, out int failedStepIndex)
    {
        var steps = definition.Steps;
        failedStepIndex = group.Start;

        // Two members writing the same place: run one after the other the later always won; at
        // the same time the survivor depends on timing, and a file can be torn.
        var outputs = new Dictionary<string, WispStep>(StringComparer.OrdinalIgnoreCase);
        var saves = new Dictionary<string, WispStep>(StringComparer.OrdinalIgnoreCase);
        for (var m = group.Start; m < group.End; m++)
        {
            var step = steps[m];
            if (!string.IsNullOrWhiteSpace(step.OutputTo) && !outputs.TryAdd(step.OutputTo.Trim(), step))
            {
                failedStepIndex = m;
                return SharedDestination(outputs[step.OutputTo.Trim()], step, "'output_to'", step.OutputTo.Trim(), group);
            }
            if (!string.IsNullOrWhiteSpace(step.SaveAs) && !saves.TryAdd(step.SaveAs.Trim(), step))
            {
                failedStepIndex = m;
                return SharedDestination(saves[step.SaveAs.Trim()], step, "'save_as'", step.SaveAs.Trim(), group);
            }
        }

        // An LLM step gets invoke_agent when the wisp has an A2A step or lists the tool, and its
        // calls go out under the wisp's session. invoke_agent allows one pending agent task per
        // session, so two LLM members could refuse each other's dispatch.
        var llmMembers = steps.Skip(group.Start).Take(group.Count).Where(s => s.Mode == StepMode.Llm).ToList();
        if (llmMembers.Count >= 2 && OffersInvokeAgent(definition))
        {
            failedStepIndex = IndexOf(steps, llmMembers[1].Id);
            return $"Steps '{llmMembers[0].Id}' and '{llmMembers[1].Id}' in parallel group '{group.Name}' are Llm steps, and this wisp " +
                   $"gives Llm steps '{InvokeAgentTool}' (it has an A2A step or lists the tool). invoke_agent allows one pending agent " +
                   "task per session, so two Llm steps running at once could refuse each other. Keep at most one Llm step in the group, " +
                   "or move the agent call to its own step.";
        }

        return null;
    }

    private const string InvokeAgentTool = "invoke_agent";

    // Whether BuildLlmStepTools would give an Llm step invoke_agent.
    private static bool OffersInvokeAgent(WispDefinition definition) =>
        definition.Steps.Any(s => s.Mode == StepMode.Direct && s.Gateway == GatewayType.A2A)
        || (definition.Tools ?? []).Any(t => string.Equals(t?.Trim(), InvokeAgentTool, StringComparison.OrdinalIgnoreCase));

    private static string SharedDestination(WispStep first, WispStep second, string field, string value, Group group) =>
        $"Steps '{first.Id}' and '{second.Id}' in parallel group '{group.Name}' both have {field} \"{value}\". They run at the same " +
        "time, so which one's output is kept would depend on timing. Give each its own, or take one out of the group.";

    private static bool IsSibling(string id, WispStep step, HashSet<string> memberIds) =>
        memberIds.Contains(id) && !string.Equals(id, step.Id, StringComparison.OrdinalIgnoreCase);

    private static string ReadsSibling(WispStep step, string siblingId, Group group) =>
        $"Step '{step.Id}' reads step '{siblingId}', which runs at the same time in parallel group '{group.Name}'. " +
        $"Move '{step.Id}' after the group, or take it out of the group.";

    private static string CanonicalId(IReadOnlyList<WispStep> steps, string id) =>
        IndexOf(steps, id) is var i and >= 0 ? steps[i].Id : id;

    private static int IndexOf(IReadOnlyList<WispStep> steps, string id)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            if (string.Equals(steps[i].Id, id, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>Every step id a <c>ran</c> operator names anywhere in <paramref name="element"/>.</summary>
    private static IEnumerable<string> RanTargets(JsonElement? element)
    {
        if (element is not { } root)
            yield break;
        var pending = new Stack<JsonElement>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            switch (current.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in current.EnumerateObject())
                    {
                        if (property.Name == "ran" && property.Value.ValueKind == JsonValueKind.String)
                            yield return property.Value.GetString()!;
                        else
                            pending.Push(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in current.EnumerateArray())
                        pending.Push(item);
                    break;
            }
        }
    }

    private static WispStepError Error(string message) => new()
    {
        Category = FailureCategory.Structural,
        Message = message
    };
}

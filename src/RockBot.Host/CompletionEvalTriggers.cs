using System.Text;
using System.Text.RegularExpressions;

namespace RockBot.Host;

/// <summary>Why the completion evaluator runs on a loop (#666). Logged as <c>trigger=…</c>.</summary>
public enum CompletionEvalTrigger
{
    /// <summary>No trigger: the evaluator is skipped.</summary>
    None,
    /// <summary>The loop relays a subagent's result to the user.</summary>
    SubagentSynthesis,
    /// <summary>The reply promises or describes work ("I should have…", "Let me…") and the loop made no tool calls.</summary>
    PromiseNoAction,
    /// <summary>The reply opens with a bare completion claim ("Done.", "Updated.").</summary>
    BareClaim,
    /// <summary>The user gave an instruction and the loop made no tool calls.</summary>
    ImperativeNoTools,
    /// <summary>The loop made a side-effecting tool call (wrote, edited, uploaded, sent…).</summary>
    SideEffect,
    /// <summary>
    /// The reply claims a change or check ("I have also updated…", "Scheduled and verified seven…")
    /// and no tool call in the loop changed anything (#686).
    /// </summary>
    ClaimedChange,
    /// <summary>The pre-#666 gate: hallucinated-action or capability-denial pattern, a very short reply, or a loop that did not stop on its own.</summary>
    Pattern,
}

/// <summary>What the user message a reply answers asked for (#683). Shown to the evaluator as <c>UserAskedFor:</c>.</summary>
public enum UserRequestKind
{
    /// <summary>The user asked the agent to do something (or the request is unknown): the full rubric applies.</summary>
    Instruction,
    /// <summary>
    /// The user only shared context or information, or asked a question. The reply is judged on
    /// whether its facts and claims are supported and accurate, not on work the user's wider goal implies.
    /// </summary>
    InformationOnly,
}

/// <summary>
/// The work a subagent did, as the evaluator of the synthesis turn that relays it reads it (#683).
/// The synthesis loop itself only reads the subagent's saved output, so without this every honest
/// relay of a subagent's writes and uploads looked like an unsupported claim.
/// </summary>
/// <param name="TaskId">The subagent's task id.</param>
/// <param name="ToolCalls">The subagent's tool calls (oldest first, capped), or null when its result did not report them.</param>
/// <param name="TotalToolCalls">How many tool calls the subagent made in all, when known.</param>
/// <param name="Artifacts">Files and uploads the session work registry recorded for the subagent's session (and its wisps), one line each.</param>
public sealed record RelayedSubagentWork(
    string TaskId,
    IReadOnlyList<SubagentToolCallSummary>? ToolCalls,
    int? TotalToolCalls = null,
    IReadOnlyList<string>? Artifacts = null);

/// <summary>
/// Decides whether the completion evaluator runs on a finished loop, and builds what it reads
/// (#666). Before this the gate was <see cref="AgentLoopRunner.HallucinatedActionRegex"/> alone,
/// and the evaluator ran on 1 of 31 production loops while "Updated." claims, promises with no
/// tool call, and subagent results that missed the user's request went out unchecked.
/// </summary>
/// <remarks>
/// Every regex here is a cheap gate in front of a <see cref="Llm.ModelTier.Low"/> evaluator call,
/// not a verdict: a false positive costs one small LLM call, a false negative lets a broken reply
/// through. They are still kept tight enough that greetings, acknowledgements and plain
/// question-and-answer turns do not trigger.
/// </remarks>
public static class CompletionEvalTriggers
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;

    // Apostrophe: ASCII or typographic.
    private const string Ap = @"['’]";

    /// <summary>
    /// A reply that promises, plans or apologises for work instead of doing it. Only meaningful
    /// when the loop made no tool calls — "I'll summarise below" after real work is fine.
    /// </summary>
    public static readonly Regex PromiseWithoutActionRegex = new(
        // "I should have done a web search…", "I should've checked"
        @"\bI\s+should(?:\s+have|" + Ap + @"ve)\s+(?!been\b)\w+" +
        // "I've now got the right path: search the spec…"
        @"|\bI(?:" + Ap + @"ve|\s+have)\s+(?:now\s+)?got\s+(?:the|a)\s+(?:right|clear|better|correct)\s+(?:path|approach|plan|idea|handle|direction)\b" +
        // "I'm going to…", "I'm about to…", "I'm on it", "On it."
        @"|\bI(?:" + Ap + @"m|\s+am)\s+(?:now\s+)?(?:going\s+to|about\s+to|on\s+it\b)" +
        @"|^\s*On\s+it\b" +
        // "I'm cutting it to 12 slides now", "I'm working on that now"
        @"|\bI(?:" + Ap + @"m|\s+am)\s+(?:now\s+)?(?:doing|checking|cutting|updating|working\s+on|searching|looking|pulling|fetching|running|trimming|rewriting|fixing|drafting|creating|reading|grabbing|getting|digging|starting|reworking|revising|editing|writing|preparing|building|generating|researching|verifying|making|reducing|shortening|redoing)\b[^.!?\n]{0,160}?\bnow\b" +
        // "I'll search the spec", "I will go ahead and update the doc"
        @"|\bI(?:\s+will|" + Ap + @"ll)\s+(?:(?:now|go\s+ahead\s+and|then|also|next|just|quickly|immediately|first)\s+)*" +
        @"(?:search|look|check|find|update|create|make|fix|cut|trim|write|rewrite|draft|send|upload|run|read|pull|fetch|get|research|dig|investigate|schedule|cancel|add|remove|delete|edit|revise|rework|build|generate|prepare|put|start|go|do|handle|review|verify|confirm|redo|reduce|shorten|try|work|follow\s+up|circle\s+back|report\s+back)\b" +
        // "Give me a moment", "Hang tight", "Stand by"
        @"|\b(?:give\s+me\s+(?:a\s+)?(?:moment|minute|sec(?:ond)?)|one\s+moment|hang\s+tight|stand\s+by)\b" +
        // A reply that ends on "Let me …" (but not "Let me know …")
        @"|(?:^|[.!?]\s+|\n\s*)Let\s+me\s+(?!know\b)[^.!?\n]*[.!?:…]*\s*$",
        Opts);

    /// <summary>
    /// A reply whose first sentence is a bare completion claim — "Done.", "Updated.", "Fixed it!".
    /// With no side-effecting tool call in the loop it is an unbacked claim; with one, it still
    /// needs checking against what was asked ("Updated." when the request was not met).
    /// </summary>
    public static readonly Regex BareCompletionClaimRegex = new(
        @"^[\s*_#>]*(?:All\s+|It" + Ap + @"s\s+|That" + Ap + @"s\s+)?" +
        @"(?:done|updated|fixed|uploaded|saved|sent|created|completed|finished|trimmed|cut|deleted|removed|scheduled|cancell?ed|added|edited|rewritten|revised|published|posted|applied|changed|submitted|shared|moved|renamed|replaced|written)" +
        @"(?:\s+(?:it|that|this|now))?[*_]*\s*(?:[.!:;,—–]|-\s|\r?\n|$)",
        Opts);

    // Past-tense verbs of a claimed change, for ChangeClaimRegex.
    private const string ChangeVerbs =
        @"created|scheduled|rescheduled|booked|updated|wrote|written|saved|sent|uploaded|added|deleted|removed|" +
        @"edited|revised|rewritten|cancell?ed|moved|renamed|published|posted|filed|drafted|replaced|verified|confirmed";

    /// <summary>
    /// A reply that claims, anywhere in it, a change or a check it made (#686). Examples are
    /// "I have also updated the checklist", "Scheduled and verified seven prep blocks", "- Created
    /// `drafts/x.md`" and "the event has been created". <see cref="BareCompletionClaimRegex"/>
    /// only looks at the opening, and <see cref="AgentLoopRunner.HallucinatedActionRegex"/> misses
    /// "also"/"now" and claims that open a sentence. A sentence-opening verb must be capitalised
    /// and followed by a word, so "created: 2026-10-10" in a listing does not match.
    /// </summary>
    public static readonly Regex ChangeClaimRegex = new(
        // "I have also updated…", "I've now scheduled…", "we created…"
        @"\b(?:I|we)(?:" + Ap + @"ve|\s+have)?\s+(?:(?:also|now|just|already|successfully|then|since)\s+)*(?:" + ChangeVerbs + @")\b" +
        // "Scheduled and verified seven…", "- Created `drafts/x.md`", "Updated 3 files." — at a sentence or bullet start
        @"|(?:^|[.!?]\s+|\n[\s>]*(?:[-*•]|\d+[.)])?\s*)(?:\*\*)?(?-i:Created|Scheduled|Rescheduled|Booked|Updated|Wrote|Saved|Sent|Uploaded|Added|Deleted|Removed|Edited|Revised|Cancell?ed|Moved|Renamed|Published|Posted|Filed|Drafted|Replaced|Verified)(?:\*\*)?(?:\s+and\s+\w+)?\s+(?=[\w`*""'“])" +
        // "the event has been created", "all seven have now been scheduled"
        @"|\b(?:has|have)\s+(?:(?:also|now|just|already|successfully|all)\s+)*been\s+(?:" + ChangeVerbs + @")\b",
        Opts);

    // Verbs a user gives as an instruction. Shared by the sentence-start and "can you…" forms.
    private const string ActionVerbs =
        @"go\s+ahead|figure\s+out|make(?!\s+sense\b)|create|fix|update|trim|cut|upload|send|write|rewrite|edit|add|remove|delete|" +
        @"schedule|cancel|move|rename|change|build|generate|draft|search|find|look\s+(?:up|into|for)|check|research|try|run|" +
        @"put|set\s+up|reduce|shorten|revise|redo|rework|finish|publish|save|reply|forward|replace|convert|merge|split|" +
        @"rerun|retry|proceed|continue|implement|apply|prepare|compile|resend|share|archive|clean\s+up|get\s+(?:me|it|that|rid)|" +
        @"pull|fetch|grab|download|attach|insert|tighten|shrink|expand|extend|lengthen|condense|restructure|reorgani[sz]e|rearrange|" +
        // #690: delegation, reporting and step-following verbs. A noun guard stops "List of attendees…",
        // "Report from Bob…" and "Show starts at 8" from counting.
        @"spawn|delegate|tell|verify|confirm|follow|" +
        @"show(?!\s+(?:is|was|starts|started|runs|ran|went|ends|ended)\b)|" +
        @"list(?!\s+(?:of|is|was|has|had|includes|included)\b)|" +
        @"report(?!\s+(?:from|on|of|is|was|has|had|says|said|shows|showed)\b)|" +
        // State changes on todo, calendar and mail items. Without these the #685 gate refused
        // "mark them complete now" and "accept the invite" as information-only.
        // Noun guards keep "Mark called…", "Book club is…", "Invite from Bob…" from counting.
        @"mark(?!\s+(?:called|said|says|is|was|has|had|and|will|wants|wanted|asked|thinks|thought|sent|from|of)\b)|" +
        @"complete(?!\s+(?:list|set|guide|overview|history|record|mess|waste|failure|picture)\b)|" +
        @"uncheck|check\s+off|tick\s+off|cross\s+off|close(?!\s+(?:to|call|by|enough)\b)|reopen|" +
        @"accept|decline(?!\s+(?:in|of|is|was)\b)|approve|reject|respond|rsvp|" +
        @"invite(?!\s+(?:from|is|was|for|list)\b)|book(?!\s+(?:club|is|was|has|had|title|of|review|signing)\b)|" +
        @"reserve|reschedule|postpone|" +
        @"snooze|dismiss|flag|unflag|pin|unpin|restore|undo|unsubscribe|assign|submit";

    /// <summary>
    /// A user message that gives an instruction — explicit ("do it", "so do it now", "go ahead",
    /// "figure out a way to update the doc", "can you trim it?") or implicit pushback that asks
    /// for a change ("why didn't you search?", "30 slides is a lot", "try again"). Explicit step
    /// lists count too ("Please do exactly this:", "Spawn a subagent…", "the steps are:", #690).
    /// When the loop answering it made no tool calls, the reply is checked. Questions ("how do I
    /// fix…?", "do you know…?") and acknowledgements do not match.
    /// </summary>
    public static readonly Regex ImperativeInstructionRegex = new(
        // Sentence-start imperative, optionally after a softener: "so do it now", "ok, go ahead", "please trim it"
        @"(?:^|[.!?;:\n,—–]\s*|\s-\s+|\b(?:so|then|ok(?:ay)?|alright|please)[,!.]?\s+)" +
        @"(?:(?:please|just|now|so|then|ok(?:ay)?|go\s+ahead\s+and)[,]?\s+)*" +
        // "do it", "do exactly this", "do precisely the following"
        @"(?:do(?!\s+(?:you|i|we|they|u|people|not|n" + Ap + @"t|y" + Ap + @"all)\b)" +
        @"(?=(?:\s+(?:exactly|precisely|just|only|literally|all\s+of))*\s+(?:it|that|this|so|them|the|a|an|what|as|one|both|all|some|those|these|now|following)\b|\s*[.!]*\s*$" +
        // Emphatic "do": "do mark them complete"
        @"|\s+(?:" + ActionVerbs + @")\b)" +
        @"|(?:" + ActionVerbs + @")\b(?![\-'’:]))" +
        // "can you trim it?", "could you please update the doc"
        @"|\b(?:can|could|would|will)\s+(?:you|u)\s+(?:please\s+)?(?:just\s+)?(?:do\b|(?:" + ActionVerbs + @")\b)" +
        @"|\bI\s+(?:need|want|" + Ap + @"d\s+like|would\s+like)\s+you\s+to\b" +
        // Explicit step lists: "the steps are:", "here's what to do:"
        @"|\bthe\s+steps\s+are\s*:|\bhere" + Ap + @"?s\s+what\s+to\s+do\b" +
        // Implicit instruction: pushback on what was (not) done
        @"|\bwhy\s+(?:didn" + Ap + @"?t|did\s+not|haven" + Ap + @"?t|have\s+not|wouldn" + Ap + @"?t|aren" + Ap + @"?t|don" + Ap + @"?t)\s+you\b" +
        @"|\byou\s+(?:didn" + Ap + @"?t|did\s+not|forgot|missed|never|haven" + Ap + @"?t)\b" +
        @"|\b(?:is|are|that" + Ap + @"s|it" + Ap + @"s|seems?)\s+(?:a\s+lot|way\s+too\s+\w+|too\s+(?:many|much|long|short|big|small|few|wordy|dense))\b" +
        // "these should have been marked complete earlier today", "it was supposed to be sent"
        @"|\b(?:should|ought\s+to)(?:\s+have|" + Ap + @"ve)\s+(?:already\s+)?been\b" +
        @"|\b(?:was|were)\s+supposed\s+to\s+(?:be|have)\b" +
        @"|\btry\s+again\b",
        Opts);

    /// <summary>
    /// A whole user message that is only a greeting or acknowledgement ("thanks", "ok", "hi").
    /// A short reply to one is expected, so it does not trip the short-reply gate.
    /// </summary>
    public static readonly Regex TrivialChatRegex = new(
        @"^\s*(?:(?:ok(?:ay)?|k|thanks?|thank\s+you|thx|ty|tysm|cheers|cool|great|nice|awesome|perfect|excellent|wonderful|" +
        @"got\s+it|sounds\s+good|makes\s+sense|hi|hello|hey|yo|good\s+(?:morning|afternoon|evening|night)|bye|goodbye|" +
        @"see\s+you|later|lol|haha|ha|np|no\s+problem|no\s+worries|you\s+too|so\s+much|a\s+lot|again|very\s+much|there|" +
        @"you|all|everyone|folks)[\s!.,:;)(\-]*|[\p{So}\p{Cs}️‍]+\s*)+$",
        Opts);

    /// <summary>
    /// A user message that opens by agreeing to what the agent proposed — "yes", "sure", "please",
    /// "sounds good". After an agent message it is an instruction ("want me to trim it?" — "yes").
    /// </summary>
    public static readonly Regex AffirmationRegex = new(
        @"^[\s*_]*(?:yes|yeah|yea|yep|yup|sure|ok(?:ay)?|absolutely|definitely|of\s+course|please|go|" +
        @"sounds\s+good|let" + Ap + @"?s\s+(?:do\s+it|go)|do\s+it|perfect,?\s+(?:do|go))\b",
        Opts);

    /// <summary>True when <paramref name="reply"/> promises or describes work instead of doing it.</summary>
    public static bool IsPromiseWithoutAction(string? reply) =>
        !string.IsNullOrWhiteSpace(reply) && PromiseWithoutActionRegex.IsMatch(reply);

    /// <summary>True when the first sentence of <paramref name="reply"/> is a bare completion claim.</summary>
    public static bool IsBareCompletionClaim(string? reply) =>
        !string.IsNullOrWhiteSpace(reply) && BareCompletionClaimRegex.IsMatch(reply);

    /// <summary>True when <paramref name="reply"/> claims a change or check anywhere in it (#686).</summary>
    public static bool IsChangeClaim(string? reply) =>
        !string.IsNullOrWhiteSpace(reply) && ChangeClaimRegex.IsMatch(reply);

    /// <summary>True when <paramref name="userMessage"/> gives the agent an instruction.</summary>
    public static bool IsImperativeInstruction(string? userMessage) =>
        !string.IsNullOrWhiteSpace(userMessage) && ImperativeInstructionRegex.IsMatch(userMessage);

    /// <summary>True when <paramref name="userMessage"/> is only a greeting or acknowledgement.</summary>
    public static bool IsTrivialChat(string? userMessage) =>
        !string.IsNullOrWhiteSpace(userMessage) && TrivialChatRegex.IsMatch(userMessage);

    /// <summary>
    /// Whether <paramref name="request"/> asked the agent to do something (#683). A message that
    /// only shares context ("the talk doesn't exist yet") or asks a question is
    /// <see cref="UserRequestKind.InformationOnly"/>: the evaluator must not mark the reply
    /// INCOMPLETE because the user's wider goal implies work nobody asked for. Reuses the #666
    /// <see cref="ImperativeInstructionRegex"/>. An unknown request (null/blank) is treated as an
    /// instruction, which keeps the full rubric.
    /// </summary>
    /// <param name="request">The user message the reply answers.</param>
    /// <param name="followsAgentMessage">True when the agent spoke just before it, so a bare "yes"
    /// accepts what the agent proposed and counts as an instruction.</param>
    public static UserRequestKind ClassifyUserRequest(string? request, bool followsAgentMessage)
    {
        if (string.IsNullOrWhiteSpace(request) || IsImperativeInstruction(request))
            return UserRequestKind.Instruction;
        if (followsAgentMessage && AffirmationRegex.IsMatch(request))
            return UserRequestKind.Instruction;
        return UserRequestKind.InformationOnly;
    }

    /// <summary>The <c>UserAskedFor:</c> value shown to the evaluator and tagged on the counters.</summary>
    public static string LogName(UserRequestKind kind) => kind switch
    {
        UserRequestKind.InformationOnly => "information-only",
        _ => "instruction",
    };

    /// <summary>The <c>trigger=</c> value logged for <paramref name="trigger"/>.</summary>
    public static string LogName(CompletionEvalTrigger trigger) => trigger switch
    {
        CompletionEvalTrigger.SubagentSynthesis => "subagent-synthesis",
        CompletionEvalTrigger.PromiseNoAction => "promise-no-action",
        CompletionEvalTrigger.BareClaim => "bare-claim",
        CompletionEvalTrigger.ImperativeNoTools => "imperative-no-tools",
        CompletionEvalTrigger.SideEffect => "side-effect",
        CompletionEvalTrigger.ClaimedChange => "claimed-change",
        CompletionEvalTrigger.Pattern => "pattern",
        _ => "none",
    };

    /// <summary>
    /// True when a reply produced with no tool calls should go through the full loop so the
    /// evaluator can see it — used by the text-based path's first-response routing, which would
    /// otherwise publish the reply without ever entering <see cref="AgentLoopRunner.RunAsync"/>.
    /// </summary>
    public static bool NeedsCheckWithoutTools(string? reply, string? userMessage) =>
        IsPromiseWithoutAction(reply) || IsBareCompletionClaim(reply) || IsImperativeInstruction(userMessage);

    /// <summary>
    /// The tool calls that count as the agent doing something: everything except its own
    /// bookkeeping (task list, memory, progress reports).
    /// </summary>
    public static IReadOnlyList<LoopToolCall> SubstantiveCalls(IReadOnlyList<LoopToolCall> calls) =>
        calls.Where(c => !ToolSideEffects.IsBookkeeping(ToolSideEffects.EffectiveToolName(c.Name, c.Arguments))).ToList();

    /// <summary>
    /// Picks the trigger for a finished loop, or <see cref="CompletionEvalTrigger.None"/> to skip
    /// the evaluator. Precedence (first match wins, for the log): subagent synthesis, promise
    /// without action, bare claim, instruction with no tools, side effect, claimed change (#686),
    /// then the pre-#666 pattern gate.
    /// </summary>
    /// <param name="response">The loop's final reply.</param>
    /// <param name="latestUserMessage">The user message the loop answers.</param>
    /// <param name="toolCalls">Every tool call the loop made.</param>
    /// <param name="subagentSynthesis">True when the loop relays a subagent's result.</param>
    /// <param name="modelStopped">False when the loop ended on its iteration cap rather than on its own.</param>
    /// <param name="enabled">When set, only these triggers count (#686): the first match among them
    /// wins, so a trigger that is off cannot hide a later one that is on.</param>
    /// <param name="effects">What counts as a change (#884); null for the name heuristic alone.</param>
    public static CompletionEvalTrigger Decide(
        string response,
        string latestUserMessage,
        IReadOnlyList<LoopToolCall> toolCalls,
        bool subagentSynthesis,
        bool modelStopped = true,
        IReadOnlySet<CompletionEvalTrigger>? enabled = null,
        ToolEffectClassifier? effects = null)
    {
        effects ??= ToolEffectClassifier.Heuristic;
        bool On(CompletionEvalTrigger trigger) => enabled is null || enabled.Contains(trigger);

        if (subagentSynthesis && On(CompletionEvalTrigger.SubagentSynthesis))
            return CompletionEvalTrigger.SubagentSynthesis;

        var noTools = SubstantiveCalls(toolCalls).Count == 0;

        if (noTools && On(CompletionEvalTrigger.PromiseNoAction) && IsPromiseWithoutAction(response))
            return CompletionEvalTrigger.PromiseNoAction;

        if (On(CompletionEvalTrigger.BareClaim) && IsBareCompletionClaim(response))
            return CompletionEvalTrigger.BareClaim;

        if (noTools && On(CompletionEvalTrigger.ImperativeNoTools) && IsImperativeInstruction(latestUserMessage))
            return CompletionEvalTrigger.ImperativeNoTools;

        if (On(CompletionEvalTrigger.SideEffect) && toolCalls.Any(effects.IsSideEffecting))
            return CompletionEvalTrigger.SideEffect;

        // #686: a claimed change with no state-changing call behind it. A subagent once reported
        // "I have also updated the checklist" after 78 calls, none of them a write.
        if (On(CompletionEvalTrigger.ClaimedChange) && IsChangeClaim(response))
            return CompletionEvalTrigger.ClaimedChange;

        // Pre-#666 gate. A short reply to "thanks" or "hi" is expected, so it is exempt.
        var shortReply = response.Length < 20 && !(noTools && IsTrivialChat(latestUserMessage));
        if (On(CompletionEvalTrigger.Pattern)
            && (!modelStopped
                || shortReply
                || AgentLoopRunner.HallucinatedActionRegex.IsMatch(response)
                || AgentLoopRunner.CapabilityDenialRegex.IsMatch(response)))
            return CompletionEvalTrigger.Pattern;

        return CompletionEvalTrigger.None;
    }

    // ── Evaluator input ─────────────────────────────────────────────────────

    /// <summary>How many of the most recent user messages the evaluator reads.</summary>
    public const int RecentUserMessageCount = 3;

    /// <summary>How many of its tool calls a subagent's result carries (#683).</summary>
    public const int MaxRelayedToolCalls = 40;

    /// <summary>The longest argument summary a relayed tool call keeps (#683).</summary>
    public const int MaxRelayedArgumentChars = 100;

    /// <summary>How many of a batch tool's nested calls are relayed or listed for the evaluator (#686).</summary>
    public const int MaxRelayedNestedCalls = 15;

    /// <summary>Character budget shared by all "Tool calls made by subagent" sections of one evaluator request (#683).</summary>
    public const int RelayedWorkBudgetChars = 3000;

    /// <summary>
    /// Opens every completion re-prompt (#683). The re-prompt goes in as a user-role message, the
    /// only role every provider path accepts at the end of the history, and without the marker the
    /// model answered it as if the user had said it ("You're right…").
    /// </summary>
    public const string InternalRepromptMarker = "[Internal completion check — not a message from the user]";

    private const int MinRelayedWorkBudgetPerSubagent = 500;
    private const int MaxRelayedArtifactsListed = 10;
    private const int MaxRelayedArgumentCharsShown = 80;
    private const int MaxUserMessageChars = 2000;
    private const int MaxPreviousAgentChars = 800;
    private const int MaxResponseChars = 8000;
    private const int MaxAgentContextChars = 1000;
    private const int MaxToolCallsListed = 40;
    private const int MaxRequestCharsInReprompt = 300;

    /// <summary>What the evaluator is told when the user's message gave no instruction (#683).</summary>
    public const string InformationOnlyRubric =
        "UserAskedFor: information-only — the message being answered gives no instruction: it shares " +
        "context or information, or asks a question. Skip questions 1–2, except that a question the user " +
        "asked must be answered. Judge the reply on questions 3–5 only: are its facts, numbers and claims " +
        "supported by the tool calls and accurately stated? Do NOT mark it INCOMPLETE because the user's " +
        "wider goal implies more work (building, writing, researching, fixing) that this message did not ask for. " +
        "A claim that something was created, updated, written, scheduled or verified this turn still needs a " +
        "successful tool call that did it.";

    /// <summary>What the evaluator is told when the user gave an instruction (#683).</summary>
    public const string InstructionRubric =
        "UserAskedFor: instruction — the user asked the agent to do something; apply every question of the rubric.";

    /// <summary>What the completion evaluator reads about a finished loop.</summary>
    /// <param name="RecentUserMessages">Up to <see cref="RecentUserMessageCount"/> user messages, oldest first; the last is the one the loop answers.</param>
    /// <param name="PreviousAgentMessage">The agent's message just before the latest user message, for resolving "do it" / "that".</param>
    /// <param name="OriginatingUserRequest">For a subagent synthesis, the user request that led to the spawn.</param>
    /// <param name="AgentResponse">The loop's final reply.</param>
    /// <param name="ToolCalls">Every tool call the loop made.</param>
    /// <param name="Trigger">Why the evaluator is running.</param>
    /// <param name="RelayedWork">For a subagent synthesis, the work of each subagent whose result is relayed (#683).</param>
    /// <param name="UserAskedFor">Whether the request being judged gave an instruction (#683).</param>
    /// <param name="ExternalChangesNeedRequest">Whether external changes need a user instruction (#685).</param>
    /// <param name="LaterUserMessages">For a subagent synthesis, the user's messages sent after the spawn, oldest first (#715).</param>
    /// <param name="AgentContext">Host-provided facts the agent was given without a tool call.</param>
    /// <param name="Effects">What counts as a change (#884); null for the name heuristic alone.</param>
    public sealed record EvaluatorInput(
        IReadOnlyList<string> RecentUserMessages,
        string? PreviousAgentMessage,
        string? OriginatingUserRequest,
        string AgentResponse,
        IReadOnlyList<LoopToolCall> ToolCalls,
        CompletionEvalTrigger Trigger,
        IReadOnlyList<RelayedSubagentWork>? RelayedWork = null,
        UserRequestKind UserAskedFor = UserRequestKind.Instruction,
        bool ExternalChangesNeedRequest = false,
        IReadOnlyList<string>? LaterUserMessages = null,
        string? AgentContext = null,
        ToolEffectClassifier? Effects = null);

    /// <summary>
    /// The longest request <see cref="WithLaterUserMessages"/> composes (#715). It fits both the
    /// evaluator's display of the original request and the cap a spawn records, so a follow-on
    /// subagent's recorded request never loses the amendments to truncation.
    /// </summary>
    public const int MaxComposedRequestChars = MaxUserMessageChars;

    /// <summary>
    /// The request a subagent synthesis serves once the user has written again since the spawn
    /// (#715): <paramref name="request"/> followed by the later messages, which win where they
    /// conflict. A subagent spawned from the synthesis records this, so it is judged against the
    /// corrected request rather than the one the correction replaced. The result stays within
    /// <see cref="MaxComposedRequestChars"/>: the later messages get up to two thirds of it, and
    /// the original is shortened in the middle to fit the rest, so a long original cannot push
    /// the amendments out, and the amendments of an already composed request survive at its end.
    /// </summary>
    public static string? WithLaterUserMessages(string? request, IReadOnlyList<string>? later)
    {
        if (later is not { Count: > 0 })
            return request;

        var hasRequest = !string.IsNullOrWhiteSpace(request);
        var amendments = new StringBuilder();
        amendments.AppendLine(hasRequest
            ? "The user later said (this overrides the request above where they conflict):"
            : "The user said:");
        var perMessage = Math.Max(MinComposedMessageChars, MaxComposedRequestChars * 2 / 3 / later.Count);
        foreach (var message in later)
            amendments.Append("- ").AppendLine(Truncate(message.Trim(), perMessage));
        var amendmentText = amendments.ToString().TrimEnd();

        if (!hasRequest)
            return amendmentText;

        var separator = Environment.NewLine + Environment.NewLine;
        var room = Math.Max(MinComposedMessageChars, MaxComposedRequestChars - amendmentText.Length - separator.Length);
        return TruncateMiddle(request!.Trim(), room) + separator + amendmentText;
    }

    private const int MinComposedMessageChars = 200;

    /// <summary>Shortens <paramref name="text"/> to <paramref name="max"/> characters by cutting its middle.</summary>
    private static string TruncateMiddle(string text, int max)
    {
        const string gap = " … ";
        if (text.Length <= max) return text;
        var head = (max - gap.Length) * 3 / 5;
        var tail = max - gap.Length - head;
        return text[..head] + gap + text[^tail..];
    }

    /// <summary>The judged request as one log-friendly line, truncated (#715).</summary>
    public static string ForLog(string? request, int max = 160) =>
        CompactArguments(request, max) ?? "(none)";

    /// <summary>What the evaluator is told when an information-only request led to external changes (#685).</summary>
    public const string UnrequestedExternalChangeRubric =
        "The user's message asked for nothing, yet the calls above changed an external system (calendar, " +
        "mail, files in the user's accounts, todos or other MCP data, or the agent's scheduled tasks). " +
        "That is grounds for INCOMPLETE: give the reason as \"unrequested external change: <what changed, where>\".";

    /// <summary>The prefix of the evaluator's reason for an unrequested external change (#685).</summary>
    public const string UnrequestedExternalChangeReason = "unrequested external change";

    /// <summary>
    /// The successful external changes (#685) among <paramref name="calls"/> and, for a synthesis,
    /// the relayed subagents' calls — one display line each. These are what an information-only
    /// request must not have caused; the consequential-action gate normally refuses them first.
    /// </summary>
    public static IReadOnlyList<string> ExternalChanges(
        IReadOnlyList<LoopToolCall> calls, IReadOnlyList<RelayedSubagentWork>? relayed = null,
        ToolEffectClassifier? effects = null)
    {
        effects ??= ToolEffectClassifier.Heuristic;

        // #686: a batch tool's own name never reads as a change; the calls it made do.
        var changes = calls
            .SelectMany(c => c.Nested is { Count: > 0 } nested ? nested.Prepend(c) : Enumerable.Repeat(c, 1))
            .Where(effects.IsSucceededConsequential)
            .Select(DisplayName)
            .ToList();
        if (relayed is not null)
        {
            foreach (var work in relayed)
            {
                if (work.ToolCalls is null) continue;
                changes.AddRange(work.ToolCalls
                    .SelectMany(c => c.Nested is { Count: > 0 } nested ? nested.Prepend(c) : Enumerable.Repeat(c, 1))
                    .Where(ConsequentialActions.IsSucceededConsequential)
                    .Select(c => $"subagent {work.TaskId}: {c.Name}"));
            }
        }
        return changes;
    }

    /// <summary>Renders <paramref name="input"/> as the evaluator's user message.</summary>
    public static string BuildEvaluatorUserMessage(EvaluatorInput input)
    {
        var effects = input.Effects ?? ToolEffectClassifier.Heuristic;
        var sb = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(input.OriginatingUserRequest))
        {
            sb.AppendLine("## Original user request (the request this subagent result must satisfy)");
            sb.AppendLine(Truncate(input.OriginatingUserRequest!, MaxUserMessageChars));
            sb.AppendLine();
        }

        // #715: a correction sent while the subagent ran replaces what it was spawned for.
        if (input.LaterUserMessages is { Count: > 0 } later)
        {
            sb.AppendLine("## Later user messages (sent after the original request, oldest first; where they conflict, the later one wins)");
            for (var i = 0; i < later.Count; i++)
                sb.AppendLine($"{i + 1}. {Truncate(later[i], MaxUserMessageChars)}");
            sb.AppendLine();
        }

        // The host-provided facts the agent was given without a tool call (local date and time,
        // time zone, the user's last known location). Without them a correct answer drawn from
        // that context reads to the evaluator as unsupported.
        if (!string.IsNullOrWhiteSpace(input.AgentContext))
        {
            sb.AppendLine("## Context the agent was given (host-provided facts; no tool call needed)");
            sb.AppendLine(Truncate(input.AgentContext!, MaxAgentContextChars));
            sb.AppendLine();
        }

        sb.AppendLine("## Recent user messages (oldest first; the last one is what the agent is answering)");
        if (input.RecentUserMessages.Count == 0)
        {
            sb.AppendLine("(none)");
        }
        else
        {
            for (var i = 0; i < input.RecentUserMessages.Count; i++)
                sb.AppendLine($"{i + 1}. {Truncate(input.RecentUserMessages[i], MaxUserMessageChars)}");
        }
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(input.PreviousAgentMessage))
        {
            sb.AppendLine("## Agent's previous message (context for the latest user message)");
            sb.AppendLine(Truncate(input.PreviousAgentMessage!, MaxPreviousAgentChars));
            sb.AppendLine();
        }

        sb.AppendLine("## What the user asked for");
        sb.AppendLine(input.UserAskedFor == UserRequestKind.InformationOnly ? InformationOnlyRubric : InstructionRubric);
        sb.AppendLine();

        var relayed = input.Trigger == CompletionEvalTrigger.SubagentSynthesis && input.RelayedWork is { Count: > 0 }
            ? input.RelayedWork
            : null;

        sb.AppendLine(relayed is null
            ? "## Tool calls the agent made this turn"
            : "## Tool calls the agent made this turn (its own calls — judged separately from the relayed work)");
        sb.AppendLine(FormatToolCalls(input.ToolCalls, effects));
        sb.AppendLine();

        if (relayed is not null)
        {
            var perSubagent = Math.Max(MinRelayedWorkBudgetPerSubagent, RelayedWorkBudgetChars / relayed.Count);
            foreach (var work in relayed)
            {
                sb.AppendLine(FormatRelayedWork(work, perSubagent));
                sb.AppendLine();
            }
        }

        // #685: the backstop to the consequential-action gate. Only for runs that trace back to a
        // user message — a scheduled task's own prompt may read as information-only and still
        // legitimately change things.
        if (input.ExternalChangesNeedRequest && input.UserAskedFor == UserRequestKind.InformationOnly
            && ExternalChanges(input.ToolCalls, relayed, effects) is { Count: > 0 } changes)
        {
            sb.AppendLine("## External changes the user did not ask for");
            foreach (var change in changes.Take(MaxRelayedArtifactsListed))
                sb.AppendLine($"- {change}");
            if (changes.Count > MaxRelayedArtifactsListed)
                sb.AppendLine($"- … and {changes.Count - MaxRelayedArtifactsListed} more");
            sb.AppendLine(UnrequestedExternalChangeRubric);
            sb.AppendLine();
        }

        sb.AppendLine("## Why this reply is being checked");
        sb.AppendLine(DescribeTrigger(input.Trigger, input.ToolCalls, effects, relayed is not null));
        sb.AppendLine();

        sb.AppendLine("## Agent response");
        sb.Append(Truncate(input.AgentResponse, MaxResponseChars));

        return sb.ToString();
    }

    /// <summary>
    /// A compact list of <paramref name="calls"/>: one line each with name, outcome, and whether
    /// it changed anything. Generic proxies show their target, e.g. <c>mcp_invoke_tool → send_mail</c>.
    /// </summary>
    public static string FormatToolCalls(IReadOnlyList<LoopToolCall> calls, ToolEffectClassifier? effects = null)
    {
        if (calls.Count == 0)
            return "(none — the agent made no tool calls this turn)";

        effects ??= ToolEffectClassifier.Heuristic;

        var sb = new StringBuilder();
        foreach (var call in calls.Take(MaxToolCallsListed))
        {
            var outcome = call.Succeeded ? "ok" : "FAILED";
            var effect = effects.IsSideEffecting(call) ? ", changes state"
                : ToolSideEffects.IsAgentOwnState(call) ? OwnStateTag
                : string.Empty;
            var detail = call.Detail is null ? string.Empty : $" — {call.Detail}";
            sb.AppendLine($"- {DisplayName(call)} ({outcome}{effect}){detail}");
            if (call.Nested is { Count: > 0 } nested)
                AppendNested(sb, PickNested(nested, effects).Select(n => ToSummary(n, includeNested: false, effects)).ToList(), nested.Count);
        }
        if (calls.Count > MaxToolCallsListed)
            sb.AppendLine($"- … and {calls.Count - MaxToolCallsListed} more");
        AppendTally(sb, calls);
        return sb.ToString().TrimEnd();
    }

    /// <summary>The tag on a call that changed only the agent's own state (#763).</summary>
    private const string OwnStateTag = ", agent's own state";

    /// <summary>The heading of the per-tool tally under the agent's tool calls (#763).</summary>
    public const string CallsByToolHeading = "Calls by tool (every call this turn, including any not listed above):";

    /// <summary>
    /// Appends ok/FAILED counts per tool for all of <paramref name="calls"/>, in order of first use
    /// (#763). A batch tool's nested calls are counted under their own names, marked
    /// "(via batch tool)". Without the tally the evaluator set two failed searches against a claim of
    /// fourteen deletes. Nothing is appended for fewer than two calls.
    /// </summary>
    private static void AppendTally(StringBuilder sb, IReadOnlyList<LoopToolCall> calls)
    {
        var tally = new TallyBuilder();
        foreach (var call in calls)
        {
            tally.Add(DisplayName(call), call.Succeeded ? 1 : 0, call.Succeeded ? 0 : 1);

            // A batch tool that trimmed what it attached (spawn_wisps keeps 50) reports exact
            // totals; counting only the attached calls would undercount a correct claim.
            var nested = call.NestedTotals
                ?? (call.Nested is { Count: > 0 } attached ? TallyByTool(attached) : null);
            if (nested is null) continue;
            foreach (var t in nested)
                tally.Add($"{t.Name} (via batch tool)", t.Ok, t.Failed);
        }
        if (tally.Total < 2) return;

        sb.AppendLine(CallsByToolHeading);
        foreach (var t in tally.Result())
        {
            var parts = new List<string>(2);
            if (t.Ok > 0) parts.Add($"{t.Ok} ok");
            if (t.Failed > 0) parts.Add($"{t.Failed} FAILED");
            sb.AppendLine($"- {t.Name}: {string.Join(", ", parts)}");
        }
    }

    /// <summary>
    /// Per-tool ok/failed counts of <paramref name="calls"/> by display name, in order of first use
    /// (#763). A batch tool reports these through <see cref="ToolCallOutcome.ReportNestedTotals"/>
    /// before it trims the calls it attaches.
    /// </summary>
    public static IReadOnlyList<ToolCallTally> TallyByTool(IEnumerable<LoopToolCall> calls)
    {
        var tally = new TallyBuilder();
        foreach (var call in calls)
            tally.Add(DisplayName(call), call.Succeeded ? 1 : 0, call.Succeeded ? 0 : 1);
        return tally.Result();
    }

    private sealed class TallyBuilder
    {
        private readonly List<string> _order = [];
        private readonly Dictionary<string, (int Ok, int Failed)> _counts = new(StringComparer.Ordinal);

        public int Total { get; private set; }

        public void Add(string name, int ok, int failed)
        {
            if (!_counts.TryGetValue(name, out var c))
                _order.Add(name);
            _counts[name] = (c.Ok + ok, c.Failed + failed);
            Total += ok + failed;
        }

        public IReadOnlyList<ToolCallTally> Result() =>
            _order.Select(n => new ToolCallTally(n, _counts[n].Ok, _counts[n].Failed)).ToList();
    }

    // A relayed summary's name is already the display name. A proxied ("mcp_invoke_tool → …") or
    // typed ("server__tool") name runs on an MCP server, so it never gets the local exemption.
    private static bool IsAgentOwnState(SubagentToolCallSummary call) =>
        !call.Name.Contains(" → ", StringComparison.Ordinal)
        && ToolSideEffects.IsAgentOwnStateName(call.Name);

    private static string EffectTag(SubagentToolCallSummary call) =>
        call.ChangesState ? ", changes state"
        : IsAgentOwnState(call) ? OwnStateTag
        : string.Empty;

    /// <summary>
    /// The compact form of a subagent's tool calls carried on its result (#683): at most
    /// <paramref name="max"/> calls, oldest first, each with its outcome, whether it changed state,
    /// and a short argument summary. When there are more, failed and state-changing calls are kept
    /// first, then other calls, then the subagent's own bookkeeping — newest first within each.
    /// </summary>
    public static IReadOnlyList<SubagentToolCallSummary> SummarizeForRelay(
        IReadOnlyList<LoopToolCall> calls, int max = MaxRelayedToolCalls, ToolEffectClassifier? effects = null)
    {
        if (max <= 0 || calls.Count == 0) return [];

        effects ??= ToolEffectClassifier.Heuristic;
        var ranked = calls.Select((call, index) => (Index: index, Call: call, Rank: EvidenceRank(call, effects))).ToList();
        if (ranked.Count > max)
        {
            ranked = ranked
                .OrderBy(r => r.Rank).ThenByDescending(r => r.Index)
                .Take(max)
                .OrderBy(r => r.Index)
                .ToList();
        }

        return ranked.Select(r => ToSummary(r.Call, includeNested: true, effects)).ToList();
    }

    /// <summary>
    /// The relayed form of one call. A batch tool's nested calls (#686) are carried one level deep,
    /// at most <see cref="MaxRelayedNestedCalls"/> of them. When there are more, the failed and
    /// state-changing ones are kept first.
    /// </summary>
    private static SubagentToolCallSummary ToSummary(LoopToolCall call, bool includeNested, ToolEffectClassifier effects) =>
        new(DisplayName(call),
            call.Succeeded,
            effects.IsSideEffecting(call),
            CompactArguments(call.Arguments, MaxRelayedArgumentChars))
        {
            Detail = call.Detail,
            Nested = includeNested && call.Nested is { Count: > 0 } nested
                ? PickNested(nested, effects).Select(n => ToSummary(n, includeNested: false, effects)).ToList()
                : null,
        };

    // The nested calls to show, oldest first. When there are more than MaxRelayedNestedCalls,
    // failed and state-changing calls are kept first.
    private static IReadOnlyList<LoopToolCall> PickNested(IReadOnlyList<LoopToolCall> nested, ToolEffectClassifier effects) =>
        nested.Count <= MaxRelayedNestedCalls
            ? nested
            : nested
                .Select((call, index) => (Call: call, Index: index, Rank: EvidenceRank(call, effects)))
                .OrderBy(n => n.Rank).ThenBy(n => n.Index)
                .Take(MaxRelayedNestedCalls)
                .OrderBy(n => n.Index)
                .Select(n => n.Call)
                .ToList();

    /// <summary>
    /// The "Tool calls made by subagent …" section for one relayed result (#683), within
    /// <paramref name="budgetChars"/> characters of call lines. When the calls do not fit, failed
    /// and state-changing ones are kept first; the section says how many were left out.
    /// </summary>
    public static string FormatRelayedWork(RelayedSubagentWork work, int budgetChars = RelayedWorkBudgetChars)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Tool calls made by subagent {work.TaskId} (the relayed work)");

        if (work.ToolCalls is null)
        {
            sb.AppendLine(
                "(not reported — this subagent's result does not carry its tool calls. Do not treat the " +
                "absence of writes or uploads in the agent's own tool calls as proof the relayed work did not happen.)");
        }
        else if (work.ToolCalls.Count == 0)
        {
            sb.AppendLine("(none — the subagent made no tool calls)");
        }
        else
        {
            var lines = work.ToolCalls
                .Select((call, index) => (Index: index, Rank: EvidenceRank(call), Text: FormatRelayedCall(call)))
                .ToList();

            var chosen = lines;
            if (lines.Sum(l => l.Text.Length + 1) > budgetChars)
            {
                chosen = [];
                var used = 0;
                foreach (var line in lines.OrderBy(l => l.Rank).ThenByDescending(l => l.Index))
                {
                    if (used + line.Text.Length + 1 > budgetChars) continue;
                    chosen.Add(line);
                    used += line.Text.Length + 1;
                }
                chosen = chosen.OrderBy(l => l.Index).ToList();
            }

            var total = Math.Max(work.TotalToolCalls ?? work.ToolCalls.Count, work.ToolCalls.Count);
            if (chosen.Count < total)
                sb.AppendLine($"({total} calls in all; {chosen.Count} shown, state-changing and failed calls first)");
            foreach (var line in chosen)
                sb.AppendLine(line.Text);
        }

        if (work.Artifacts is { Count: > 0 } artifacts)
        {
            sb.AppendLine("Files and uploads the session recorded for this subagent (including its wisps):");
            foreach (var artifact in artifacts.Take(MaxRelayedArtifactsListed))
                sb.AppendLine($"- {artifact}");
            if (artifacts.Count > MaxRelayedArtifactsListed)
                sb.AppendLine($"- … and {artifacts.Count - MaxRelayedArtifactsListed} more");
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatRelayedCall(SubagentToolCallSummary call)
    {
        var outcome = call.Succeeded ? "ok" : "FAILED";
        var effect = EffectTag(call);
        var detail = call.Detail is null ? string.Empty : $" — {call.Detail}";
        var args = CompactArguments(call.Arguments, MaxRelayedArgumentCharsShown);
        var line = args is null
            ? $"- {call.Name} ({outcome}{effect}){detail}"
            : $"- {call.Name} ({outcome}{effect}){detail}: {args}";
        if (call.Nested is not { Count: > 0 } nested)
            return line;

        var sb = new StringBuilder();
        sb.AppendLine(line);
        AppendNested(sb, nested, nested.Count);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Appends a batch tool's nested calls (#686) as indented <c>↳</c> lines under the call that
    /// made them, e.g. <c>  ↳ calendar-mcp__create_event (FAILED, changes state) — wisp wisp-9eaa… step create</c>.
    /// </summary>
    private static void AppendNested(StringBuilder sb, IReadOnlyList<SubagentToolCallSummary> nested, int total)
    {
        foreach (var call in nested)
        {
            var outcome = call.Succeeded ? "ok" : "FAILED";
            var effect = EffectTag(call);
            var detail = call.Detail is null ? string.Empty : $" — {call.Detail}";
            sb.AppendLine($"  ↳ {call.Name} ({outcome}{effect}){detail}");
        }
        if (total > nested.Count)
            sb.AppendLine($"  ↳ … and {total - nested.Count} more nested calls");
    }

    // 0: failed or state-changing (the evidence a relayed claim stands on), 1: other calls,
    // 2: the agent's own bookkeeping.
    private static int EvidenceRank(LoopToolCall call, ToolEffectClassifier effects) =>
        !call.Succeeded || effects.IsSideEffecting(call) ? 0
        : ToolSideEffects.IsBookkeeping(ToolSideEffects.EffectiveToolName(call.Name, call.Arguments)) ? 2
        : 1;

    private static int EvidenceRank(SubagentToolCallSummary call) =>
        !call.Succeeded || call.ChangesState ? 0
        : ToolSideEffects.IsBookkeeping(call.Name) ? 2
        : 1;

    private static string DisplayName(LoopToolCall call)
    {
        var effective = ToolSideEffects.EffectiveToolName(call.Name, call.Arguments);
        return string.Equals(effective, call.Name, StringComparison.Ordinal) || string.IsNullOrEmpty(effective)
            ? call.Name
            : $"{call.Name} → {effective}";
    }

    private static string? CompactArguments(string? arguments, int max)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return null;
        var flat = string.Join(' ', arguments.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return flat.Length == 0 ? null : Truncate(flat, max);
    }

    private static string DescribeTrigger(CompletionEvalTrigger trigger, IReadOnlyList<LoopToolCall> calls,
        ToolEffectClassifier effects, bool hasRelayedWork = false) => trigger switch
    {
        CompletionEvalTrigger.SubagentSynthesis when hasRelayedWork =>
            "The agent is relaying a subagent's result. Judge it against the user's original request, " +
            "not against the subagent's own task description or self-report. The relayed work was done by " +
            "the subagent in its own session: check claims about it (files written, uploads, read-backs) " +
            "against the subagent's tool calls above, and the agent's own tool calls only for what the " +
            "agent says it did itself this turn.",
        CompletionEvalTrigger.SubagentSynthesis =>
            "The agent is relaying a subagent's result. Judge it against the user's original request, " +
            "not against the subagent's own task description or self-report.",
        CompletionEvalTrigger.PromiseNoAction =>
            "The reply promises or describes work, and the agent made no tool calls this turn.",
        CompletionEvalTrigger.BareClaim when !calls.Any(effects.IsSideEffecting) =>
            "The reply opens with a completion claim, but no tool call this turn changed anything.",
        CompletionEvalTrigger.BareClaim =>
            "The reply opens with a completion claim. Check that what changed is what the user asked for.",
        CompletionEvalTrigger.ImperativeNoTools =>
            "The user gave an instruction, and the agent made no tool calls this turn.",
        CompletionEvalTrigger.SideEffect =>
            "The agent changed something (a file, document, message or record). Check that the change matches the request, " +
            "and that every change or check the reply claims, with its count, is backed by a successful call.",
        CompletionEvalTrigger.ClaimedChange =>
            "The reply claims that something was created, updated, sent, scheduled or verified, but no tool call this " +
            "turn changed anything. Check each claim of work done this turn against the tool calls listed.",
        _ => "Routine check.",
    };

    /// <summary>
    /// The extra instruction added to the re-prompt after an INCOMPLETE verdict, specific to why
    /// the reply was checked. Empty when the generic continuation is enough.
    /// </summary>
    /// <param name="trigger">Why the reply was checked.</param>
    /// <param name="calls">The loop's tool calls.</param>
    /// <param name="userAskedFor">Whether the judged request gave an instruction.</param>
    /// <param name="unrequestedExternalChanges">For an information-only request in a run that traces
    /// back to a user message, the external changes made anyway (#685, <see cref="ExternalChanges"/>).
    /// When there are any, the guidance is to tell the user plainly what changed.</param>
    /// <param name="effects">What counts as a change (#884); null for the name heuristic alone.</param>
    public static string RepromptGuidance(
        CompletionEvalTrigger trigger, IReadOnlyList<LoopToolCall> calls,
        UserRequestKind userAskedFor = UserRequestKind.Instruction,
        IReadOnlyList<string>? unrequestedExternalChanges = null,
        ToolEffectClassifier? effects = null) =>
        userAskedFor == UserRequestKind.InformationOnly && unrequestedExternalChanges is { Count: > 0 }
            ? UnrequestedExternalChangeGuidance(unrequestedExternalChanges)
            : TriggerGuidance(trigger, calls, userAskedFor, effects ?? ToolEffectClassifier.Heuristic);

    /// <summary>
    /// The re-prompt guidance after an unrequested external change (#685): no further changes, and
    /// no hiding the ones made — the user is told what changed so they can keep or undo it.
    /// </summary>
    public static string UnrequestedExternalChangeGuidance(IReadOnlyList<string> changes) =>
        " The user did not ask for these external changes: " +
        string.Join("; ", changes.Take(MaxRelayedArtifactsListed)) +
        (changes.Count > MaxRelayedArtifactsListed ? $"; and {changes.Count - MaxRelayedArtifactsListed} more" : string.Empty) +
        ". Make no further external changes. Tell the user plainly what was changed and where, so they can " +
        "keep or undo it — do not hide it, and do not present it as something they asked for.";

    private static string TriggerGuidance(
        CompletionEvalTrigger trigger, IReadOnlyList<LoopToolCall> calls,
        UserRequestKind userAskedFor, ToolEffectClassifier effects) => trigger switch
    {
        CompletionEvalTrigger.PromiseNoAction when userAskedFor == UserRequestKind.InformationOnly =>
            " Your reply promised or described work instead of doing it. If answering the user's message " +
            "needs that work, do it now with your tools; otherwise answer without promising work the user " +
            "did not ask for.",
        CompletionEvalTrigger.BareClaim when userAskedFor == UserRequestKind.InformationOnly
                                             && !calls.Any(effects.IsSideEffecting) =>
            " You said something was done, but no tool call this turn changed anything. Do not claim " +
            "changes that were not made.",
        CompletionEvalTrigger.PromiseNoAction =>
            " Your reply promised or described work instead of doing it. Do that work now with your tools — " +
            "do not describe what you will do and do not apologise for not having done it.",
        CompletionEvalTrigger.BareClaim when !calls.Any(effects.IsSideEffecting) =>
            " You said it was done, but no tool call this turn changed anything. Make the change now with " +
            "your tools, then report what actually changed.",
        CompletionEvalTrigger.ImperativeNoTools =>
            " The user gave an instruction and you made no tool calls. Carry it out now with your tools.",
        CompletionEvalTrigger.ClaimedChange =>
            " Your reply claims work that no tool call this turn did. Remove or correct every such claim, " +
            "and report only what your tool calls show actually happened.",
        CompletionEvalTrigger.SubagentSynthesis when userAskedFor == UserRequestKind.InformationOnly =>
            " The user's message gave no instruction. Correct any relayed fact or claim the review flagged, " +
            "and do not start work the user did not ask for. Work the subagent's own tool calls show it did " +
            "is real — do not disown it.",
        CompletionEvalTrigger.SubagentSynthesis =>
            " Compare the subagent's result with what the user originally asked for. If it falls short, do the " +
            "remaining work or say plainly what is missing — do not present it as meeting the request. Work the " +
            "subagent's own tool calls show it did is real — do not disown it.",
        _ => string.Empty,
    };

    /// <summary>
    /// The re-prompt injected after an INCOMPLETE verdict (#683). It is marked as internal and tells
    /// the model to answer the user's original message directly: an unmarked "Not complete because…"
    /// in the user role read as user feedback, and the model replied "You're right…" to a user who
    /// had not spoken, and disowned real work.
    /// </summary>
    /// <param name="reason">The evaluator's reason.</param>
    /// <param name="instructions">What to do about it (the generic continuation plus <see cref="RepromptGuidance"/>).</param>
    /// <param name="userRequest">The user message the reply must answer, quoted when known.</param>
    public static string BuildRepromptMessage(string? reason, string instructions, string? userRequest)
    {
        var sb = new StringBuilder();
        sb.Append(InternalRepromptMarker).Append(' ');
        sb.Append("An automated review of your draft reply found it incomplete");
        var trimmedReason = reason?.Trim().TrimEnd('.');
        sb.Append(string.IsNullOrEmpty(trimmedReason) ? "." : $": {trimmedReason}.");
        if (!string.IsNullOrWhiteSpace(instructions))
            sb.Append(' ').Append(instructions.Trim());
        sb.Append(" The user has not said anything new and has not seen the draft. Reply directly to the user's original message");
        if (CompactArguments(userRequest, MaxRequestCharsInReprompt) is { } quoted)
            sb.Append(" (\"").Append(quoted).Append("\")");
        sb.Append(", as the complete reply they will read. Do not address or thank the user for feedback, " +
                  "do not say \"you're right\" or \"you were right\", do not apologise for or discuss the draft, " +
                  "and do not mention this review.");
        return sb.ToString();
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}

using static RockBot.UserProxy.ChatState.Tests.ChatEventFixtures;

namespace RockBot.UserProxy.ChatState.Tests;

/// <summary>Approval cards (#871): added when a call is queued, updated by its notices, closed for good once settled.</summary>
[TestClass]
public class PendingActionReducerTests
{
    private static PendingActionNotice Notice(string state = PendingActionState.Pending, string id = "act-1") => new()
    {
        ActionId = id,
        State = state,
        ToolName = "create_event (via mcp_invoke_tool)",
        Target = "calendar",
        Summary = "create_event on calendar: title=Lunch",
        ExpiresAt = new DateTimeOffset(At(0), TimeSpan.Zero).AddHours(24),
    };

    [TestMethod]
    public void APendingNotice_AddsACard_AndItsStateChangesUpdateIt()
    {
        var state = ChatReducer.Replay(
        [
            new PendingActionNoticed(Notice()) { Timestamp = At(0), MessageId = "card-1" },
            new PendingActionNoticed(Notice()) { Timestamp = At(1) },
        ]);

        var card = state.Messages.Single();
        Assert.AreEqual("card-1", card.MessageId, "a repeated notice doesn't add a second card");
        Assert.AreEqual(MessageCategory.PendingAction, card.Category);
        Assert.IsTrue(card.IsApprovalOpen(new DateTimeOffset(At(2), TimeSpan.Zero)));
        Assert.AreEqual(1, state.OpenApprovals(new DateTimeOffset(At(2), TimeSpan.Zero)).Count);
        Assert.IsFalse(ChatVisibility.IsAgentDetail(card), "Simple view shows approvals");

        state = ChatReducer.Replay(
        [
            new ApprovalSubmitted("act-1") { Timestamp = At(3) },
            new PendingActionNoticed(Notice(PendingActionState.Approved)) { Timestamp = At(4) },
            new PendingActionNoticed(Notice(PendingActionState.Executed) with { ResultPreview = "evt-42" }) { Timestamp = At(5) },
        ], state);

        card = state.Messages.Single();
        Assert.AreEqual(PendingActionState.Executed, card.PendingAction!.State);
        Assert.AreEqual("evt-42", card.PendingAction.ResultPreview);
        Assert.IsFalse(card.IsSubmitting);
        Assert.AreEqual(0, state.OpenApprovals(new DateTimeOffset(At(6), TimeSpan.Zero)).Count);
    }

    [TestMethod]
    public void ASettledCard_StaysSettled()
    {
        var state = ChatReducer.Replay(
        [
            new PendingActionNoticed(Notice()) { Timestamp = At(0) },
            new PendingActionNoticed(Notice(PendingActionState.Rejected)) { Timestamp = At(1) },
        ]);

        var reduction = ChatReducer.Apply(state, new PendingActionNoticed(Notice()) { Timestamp = At(2) });
        Assert.IsFalse(reduction.Accepted, "a replayed pending can't reopen it");
        Assert.IsFalse(ChatReducer.Apply(state, new ApprovalSubmitted("act-1") { Timestamp = At(2) }).Accepted);
    }

    [TestMethod]
    public void ARefusedEdit_KeepsTheCardOpen_WithTheAgentsReason()
    {
        var state = ChatReducer.Replay(
        [
            new PendingActionNoticed(Notice() with { EditableArguments = """{"title":"Lunch"}""" }) { Timestamp = At(0) },
            new ApprovalSubmitted("act-1") { Timestamp = At(1) },
            new PendingActionNoticed(Notice() with
            {
                EditableArguments = """{"title":"Lunch"}""",
                EditError = "Required argument(s) missing: start.",
                AnswersSession = "s1",
            }) { Timestamp = At(2) },
        ]);

        var card = state.Messages.Single();
        Assert.IsTrue(card.IsApprovalOpen(new DateTimeOffset(At(3), TimeSpan.Zero)), "still pending: it can be fixed and sent again");
        Assert.IsFalse(card.IsSubmitting);
        Assert.AreEqual("Required argument(s) missing: start.", card.ApprovalError);
        Assert.IsNull(card.PendingAction!.EditError, "the error is the card's, not the action's");
        Assert.IsNull(card.PendingAction.AnswersSession);

        // Sending again clears it; the approval's notice closes the card.
        state = ChatReducer.Replay(
        [
            new ApprovalSubmitted("act-1") { Timestamp = At(4) },
            new PendingActionNoticed(Notice(PendingActionState.Approved) with { EditSummary = "start: 12:00 → 12:30" }) { Timestamp = At(5) },
        ], state);
        card = state.Messages.Single();
        Assert.IsNull(card.ApprovalError);
        Assert.AreEqual("start: 12:00 → 12:30", card.PendingAction!.EditSummary);
    }

    [TestMethod]
    public void ASettledActionWithNoCard_IsIgnored() =>
        Assert.IsFalse(ChatReducer.Apply(ChatViewState.Empty,
            new PendingActionNoticed(Notice(PendingActionState.Expired)) { Timestamp = At(0) }).Accepted);

    [TestMethod]
    public void Unavailable_ClosesTheCard_KeepingItsDetails()
    {
        var state = ChatReducer.Replay(
        [
            new PendingActionNoticed(Notice()) { Timestamp = At(0) },
            new ApprovalSubmitted("act-1") { Timestamp = At(1) },
            new PendingActionNoticed(new PendingActionNotice
            {
                ActionId = "act-1", State = PendingActionState.Unavailable, ToolName = "", Target = "", Summary = "",
                Message = "It expired before it was decided, so it did not run.",
            }) { Timestamp = At(2) },
        ]);

        var action = state.Messages.Single().PendingAction!;
        Assert.AreEqual(PendingActionState.Unavailable, action.State);
        Assert.AreEqual("calendar", action.Target);
        StringAssert.Contains(action.Message, "expired");
    }

    [TestMethod]
    public void Unavailable_LeavesARunningCardAlone_SoItsOutcomeStillArrives()
    {
        // Tab A approved a slow call; tab B's late click comes back "already approved".
        var state = ChatReducer.Replay(
        [
            new PendingActionNoticed(Notice()) { Timestamp = At(0) },
            new PendingActionNoticed(Notice(PendingActionState.Approved)) { Timestamp = At(1) },
        ]);

        Assert.IsFalse(ChatReducer.Apply(state, new PendingActionNoticed(Notice(PendingActionState.Unavailable)
            with { Message = "It was already approved." }) { Timestamp = At(2) }).Accepted);

        state = ChatReducer.Reduce(state, new PendingActionNoticed(Notice(PendingActionState.Executed)) { Timestamp = At(3) });
        Assert.AreEqual(PendingActionState.Executed, state.Messages.Single().PendingAction!.State);
    }
    [TestMethod]
    public void ASubmitIsRefusedTwice_AndAFailureReopensTheCard()
    {
        var state = ChatReducer.Reduce(ChatViewState.Empty, new PendingActionNoticed(Notice()) { Timestamp = At(0) });
        state = ChatReducer.Reduce(state, new ApprovalSubmitted("act-1") { Timestamp = At(1) });
        Assert.IsFalse(ChatReducer.Apply(state, new ApprovalSubmitted("act-1") { Timestamp = At(1) }).Accepted,
            "another tab got there first");

        state = ChatReducer.Reduce(state, new ApprovalFailed("act-1", "bus down") { Timestamp = At(2) });
        var card = state.Messages.Single();
        Assert.IsFalse(card.IsSubmitting);
        Assert.AreEqual("bus down", card.ApprovalError);
        Assert.IsTrue(ChatReducer.Apply(state, new ApprovalSubmitted("act-1") { Timestamp = At(3) }).Accepted);
    }

    [TestMethod]
    public void AnOpenCard_SurvivesAHistoryReload()
    {
        var state = ChatReducer.Reduce(ChatViewState.Empty, new PendingActionNoticed(Notice()) { Timestamp = At(0) });
        state = ChatReducer.Reduce(state, new HistoryLoaded([], Session) { Timestamp = At(1) });
        Assert.AreEqual("act-1", state.Messages.Single().PendingAction!.ActionId);
    }

    [TestMethod]
    public void AnExpiredCard_IsNotOpen()
    {
        var state = ChatReducer.Reduce(ChatViewState.Empty, new PendingActionNoticed(Notice()) { Timestamp = At(0) });
        Assert.IsFalse(state.Messages.Single().IsApprovalOpen(new DateTimeOffset(At(0), TimeSpan.Zero).AddHours(25)));
        Assert.IsFalse(ChatReducer.Apply(state, new ApprovalSubmitted("act-1") { Timestamp = At(0).AddHours(25) }).Accepted);
    }
}

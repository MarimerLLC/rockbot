namespace RockBot.UserProxy.Blazor.Services;

/// <summary>
/// What the user chose on an approval card (#871): approve, or reject with an optional reason. An
/// approval may carry edited arguments (#879), in the shape of
/// <see cref="PendingActionNotice.EditableArguments"/>; null approves the call as queued.
/// </summary>
public sealed record ApprovalDecision(string ActionId, bool Approve, string? Reason, string? ArgumentsJson = null);

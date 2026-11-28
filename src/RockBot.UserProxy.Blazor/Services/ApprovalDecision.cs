namespace RockBot.UserProxy.Blazor.Services;

/// <summary>What the user chose on an approval card (#871): approve, or reject with an optional reason.</summary>
public sealed record ApprovalDecision(string ActionId, bool Approve, string? Reason);
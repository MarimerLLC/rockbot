namespace RockBot.Ui.Services;

/// <summary>
/// The user this browser's transcript cache and saved responses (UI.5b) are keyed by: the
/// signed-in user's email, or "anonymous" when no one is signed in (auth off) or the identity
/// carries no email. Keyed per user so a different user on this browser never sees them. Pure
/// helper; chat.js builds the storage keys from it and holds the user for the sign-out cleanup.
/// </summary>
public static class StorageUser
{
    /// <summary>The storage user for an email: trimmed and lowercased, as the allowlist compares
    /// emails; "anonymous" when there is none.</summary>
    public static string FromEmail(string? email) =>
        string.IsNullOrWhiteSpace(email) ? "anonymous" : email.Trim().ToLowerInvariant();
}

namespace RockBot.UserProxy;

/// <summary>
/// Well-known topic names for user proxy messaging.
/// </summary>
public static class UserProxyTopics
{
    public const string UserMessage = "user.message";
    public const string UserResponse = "user.response";

    /// <summary>
    /// Broadcast structured events not tied to one turn (<see cref="SubagentStarted"/>,
    /// <see cref="SubagentFinished"/>, <see cref="ActiveStatusResponse"/> snapshots, subagent
    /// task lists), suffixed with the agent name. Older proxies don't subscribe to it.
    /// </summary>
    public const string UserEvent = "user.event";
    public const string CancelSession = "user.cancel";
    public const string ClearContext = "user.context.clear";
    public const string ConversationHistoryRequest = "user.history.request";
    public const string ConversationHistoryResponse = "user.history.response";
    public const string UserFeedback = "user.feedback";

    /// <summary>The user's answer to a handed-back MCP question shown as a form (<see cref="McpQuestionAnswer"/>).</summary>
    public const string McpAnswer = "user.mcp.answer";

    /// <summary>
    /// MCP OAuth sign-in requests from a user interface to the agent's bridge
    /// (<see cref="McpSignInStartRequest"/>, <see cref="McpSignInCallback"/>,
    /// <see cref="McpSignInListRequest"/>), suffixed with the agent name.
    /// </summary>
    public const string McpSignIn = "user.mcp.signin";

    /// <summary>
    /// Pending-approval traffic from a user interface to the agent (#871): <see cref="PendingActionDecision"/>
    /// and <see cref="PendingActionListRequest"/>, suffixed with the agent name.
    /// </summary>
    public const string ActionDecision = "user.action.decision";

    /// <summary>
    /// <see cref="UserNotification"/>s from the agent to the notification sinks (#896), suffixed
    /// with the agent name. Each sink delivers only the ones whose targets name it.
    /// </summary>
    public const string Notification = "user.notification";

    /// <summary>
    /// <see cref="UserNotificationReceipt"/>s from the sinks back to the agent (#896), suffixed with
    /// the agent name.
    /// </summary>
    public const string NotificationReceipt = "user.notification.receipt";
    public const string AgentInfoRequest = "agent.info.request";
    public const string AgentInfoResponse = "agent.info.response";
    public const string ActiveStatusRequest = "agent.status.request";
    public const string ActiveStatusResponse = "agent.status.response";

    /// <summary>
    /// <see cref="AgentIntrospectionRequest"/>s, suffixed with the agent name (#834). The answer
    /// goes to the request's reply topic, the proxy's point-to-point response topic.
    /// </summary>
    public const string AgentIntrospectionRequest = "agent.introspect.request";

    // Saved responses
    public const string SaveResponseRequest = "user.saved.save.request";
    public const string SaveResponseAck = "user.saved.save.ack";
    public const string ListSavedResponsesRequest = "user.saved.list.request";
    public const string ListSavedResponsesResponse = "user.saved.list.response";
    public const string GetSavedResponseRequest = "user.saved.get.request";
    public const string GetSavedResponseResponse = "user.saved.get.response";
    public const string DeleteSavedResponseRequest = "user.saved.delete.request";
    public const string DeleteSavedResponseAck = "user.saved.delete.ack";

    // Inbound attachments — a client hands the agent bytes, the agent writes them to the
    // shared volume and hands back a path reference. The only topic that carries bytes.
    public const string AttachmentUploadRequest = "user.attachment.upload.request";
    public const string AttachmentUploadResponse = "user.attachment.upload.response";
}

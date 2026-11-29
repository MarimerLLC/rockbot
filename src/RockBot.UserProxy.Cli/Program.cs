using RockBot.UserProxy.Cli;
using RockBot.UserProxy.Cli.Auth;
using Spectre.Console.Cli;

var app = new CommandApp<ChatCommand>();

app.Configure(config =>
{
    config.SetApplicationName("rockbot");

    config.AddCommand<ChatCommand>("chat")
        .WithDescription("Interactive chat (default), or one-shot with --message <TEXT>.")
        .WithExample(["chat", "--message", "hello"])
        .WithExample(["chat", "--rabbitmq-host", "localhost"]);

    config.AddCommand<InfoCommand>("info")
        .WithDescription("Print the agent's name and version; with --models, --pricing, --usage, --mcp, --skills, --memory, --routing or --all, what it is configured with, what it has used, and its health.")
        .WithExample(["info", "--models"])
        .WithExample(["info", "--all", "--json"]);

    config.AddCommand<StatusCommand>("status")
        .WithDescription("Show the agent's current activity (processing, subagents).");

    config.AddCommand<HistoryCommand>("history")
        .WithDescription("Print stored conversation history for a session.")
        .WithExample(["history", "--session", "cli-session"]);

    config.AddCommand<ClearCommand>("clear")
        .WithDescription("Reset the agent's in-memory conversation context for a session.");

    config.AddCommand<CancelCommand>("cancel")
        .WithDescription("Ask the agent to cancel in-flight work for a session.");

    config.AddBranch("approvals", approvals =>
    {
        approvals.SetDescription("Tool calls waiting for your approval before the agent makes an external change.");
        approvals.AddCommand<ApprovalsListCommand>("list")
            .WithDescription("List actions waiting for approval (--all includes the last day's settled ones).")
            .WithExample(["approvals", "list"]);
        approvals.AddCommand<ApprovalsApproveCommand>("approve")
            .WithDescription("Approve a pending action: the agent runs it exactly as queued, or as edited with --args/--edit.")
            .WithExample(["approvals", "approve", "act-0123456789"])
            .WithExample(["approvals", "approve", "act-0123456789", "--edit"]);
        approvals.AddCommand<ApprovalsRejectCommand>("reject")
            .WithDescription("Reject a pending action so it never runs.")
            .WithExample(["approvals", "reject", "act-0123456789", "--reason", "wrong day"]);
    });

    config.AddBranch("auth", auth =>
    {
        auth.SetDescription("Authentication flows that connect the agent to external services.");
        auth.AddCommand<McpAuthCommand>("mcp")
            .WithDescription("Sign in to an OAuth-protected MCP server the agent uses, or list them.")
            .WithExample(["auth", "mcp"])
            .WithExample(["auth", "mcp", "tasks-api"]);
    });
});

return await app.RunAsync(args);

using System.ComponentModel;
using System.Text.Json.Nodes;
using Spectre.Console;
using Spectre.Console.Cli;

/// <summary>Stops the run a thread is working on: the Host closes the run, notes the stop, and the thread's stream ends.</summary>
internal sealed class StopCommand : AsyncCommand<StopCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "[THREAD]"), Description("The thread (session) id whose run to stop. Default: the Main conversation, else cli.")]
        public string? Thread { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        if (await settings.ResolveThreadAsync(http, settings.Thread) is not { } thread)
            return 1;
        return await ApprovalCalls.RunAsync(async () =>
        {
            using var response = await http.PostAsync($"/agui/threads/{Uri.EscapeDataString(thread)}/cancel", null);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                AnsiConsole.MarkupLine($"[red]{(int)response.StatusCode}: {Markup.Escape(body)}[/]");
                return 1;
            }
            var stopped = JsonNode.Parse(body)?["stopped"]?.GetValue<bool>() == true;
            AnsiConsole.MarkupLine(stopped
                ? $"Stopped the run in {Markup.Escape(thread)}."
                : $"Nothing was running in {Markup.Escape(thread)}.");
            return 0;
        });
    }
}

using Microsoft.Extensions.Logging;

namespace MiniRockBot.Kernel.Workspace;

/// <summary>One skill from the index: its front matter and where its file is.</summary>
public sealed record SkillSummary(string Name, string Description, string Path);

/// <summary>
/// The workspace files every prompt carries: AGENTS.md, memory/MEMORY.md and the skills index.
/// A null file does not exist yet. <see cref="Error"/> is set when the workspace could not be read.
/// </summary>
public sealed record WorkspaceContext(string? Agents, string? Memory, IReadOnlyList<SkillSummary> Skills, string? Error = null)
{
    public static readonly WorkspaceContext Empty = new(null, null, []);
}

/// <summary>Reads the <see cref="WorkspaceContext"/> through the sandbox, once per model call.</summary>
public sealed class WorkspaceContextLoader(ISandbox sandbox, ILogger<WorkspaceContextLoader> logger)
{
    /// <summary>Characters of AGENTS.md or MEMORY.md carried in the prompt; the rest is left for the read tool.</summary>
    public const int MaxFileChars = 20_000;

    public async Task<WorkspaceContext> LoadAsync(CancellationToken ct)
    {
        try
        {
            var agents = sandbox.ReadFileAsync("AGENTS.md", ct);
            var memory = sandbox.ReadFileAsync("memory/MEMORY.md", ct);
            var skills = LoadSkillsAsync(ct);
            return new WorkspaceContext(Cap("AGENTS.md", await agents), Cap("memory/MEMORY.md", await memory), await skills);
        }
        catch (SandboxException ex)
        {
            // The turn goes on without the files; the model sees why, and its tools report the same.
            logger.LogWarning("The workspace could not be read for the prompt: {Message}", ex.Message);
            return WorkspaceContext.Empty with { Error = ex.Message };
        }
    }

    private async Task<IReadOnlyList<SkillSummary>> LoadSkillsAsync(CancellationToken ct)
    {
        var directories = (await sandbox.ListAsync("skills", ct)).Where(e => e.Directory).ToList();
        var skills = await Task.WhenAll(directories.Select(d => LoadSkillAsync(d.Name, ct)));
        return skills.OfType<SkillSummary>().ToList();
    }

    /// <summary>One skill; a skill that cannot be read is listed with the reason, so the rest still load.</summary>
    private async Task<SkillSummary?> LoadSkillAsync(string directory, CancellationToken ct)
    {
        var path = $"skills/{directory}/SKILL.md";
        try
        {
            var text = await sandbox.ReadFileAsync(path, ct);
            return text is null ? null : Summarize(directory, text);
        }
        catch (SandboxException ex)
        {
            return new SkillSummary(directory, $"(unreadable: {ex.Message})", path);
        }
    }

    /// <summary>Reads <c>name</c> and <c>description</c> from a SKILL.md's front matter.</summary>
    internal static SkillSummary Summarize(string directory, string text)
    {
        string? name = null, description = null;
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            foreach (var line in lines.Skip(1).TakeWhile(l => l.Trim() != "---"))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;
                var value = line[(colon + 1)..].Trim().Trim('"', '\'');
                switch (line[..colon].Trim())
                {
                    case "name": name = value; break;
                    case "description": description = value; break;
                }
            }
        }
        return new SkillSummary(
            string.IsNullOrEmpty(name) ? directory : name,
            string.IsNullOrEmpty(description) ? "(no description)" : description,
            $"skills/{directory}/SKILL.md");
    }

    private static string? Cap(string path, string? text) =>
        text is null || text.Length <= MaxFileChars
            ? text
            : text[..MaxFileChars] + $"\n\n[{path} is longer than this; read the rest with the read tool.]";
}

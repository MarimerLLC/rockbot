using System.ComponentModel;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace RockBot.Kernel.Workspace;

/// <summary>The <c>shell</c>, <c>read</c>, <c>write</c> and <c>edit</c> tools, all through the sandbox.</summary>
public static class WorkspaceTools
{
    public const int DefaultReadLines = 2000;
    public const int MaxLineLength = 2000;

    /// <summary>Most characters in one read result, so one read cannot fill the context.</summary>
    public const int MaxReadChars = 50_000;

    /// <summary>Who runs a command, for <c>rb</c>: the bridge attributes its calls to this session and run.</summary>
    internal static IReadOnlyDictionary<string, string>? Caller(AIFunctionArguments context)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (context.Context?.TryGetValue(ToolSet.SessionKey, out var value) == true && value is Store.SessionInfo session)
            values["ROCKBOT_SESSION"] = session.Id;
        if (ToolSet.RunOf(context) is { } run)
            values["ROCKBOT_RUN"] = run;
        return values.Count == 0 ? null : values;
    }

    public static IEnumerable<AIFunction> Create(ISandbox sandbox, IModelCatalog? models = null)
    {
        // A step's tool calls run in parallel; one writer at a time keeps an edit's read-replace-write whole.
        var writes = new SemaphoreSlim(1, 1);
        return
    [
        AIFunctionFactory.Create(
            async (
                AIFunctionArguments context,
                [Description("The bash command to run.")] string command,
                [Description("Working directory, relative to /work. Default: /work.")] string? cwd = null,
                [Description("Seconds before the command is killed. Default 120, most 600.")] int timeout_seconds = 120,
                CancellationToken ct = default) =>
            {
                var timeout = Math.Clamp(timeout_seconds, 1, 600);
                return Shell(await sandbox.ExecAsync(command, cwd, timeout, Caller(context), ct), timeout);
            },
            "shell",
            "Run a bash command in the sandbox, a Linux container whose workspace is /work. Returns the exit code, stdout and stderr."),

        AIFunctionFactory.Create(
            async (
                AIFunctionArguments context,
                [Description("File path, relative to /work.")] string path,
                [Description("First line to read, from 1. Default 1.")] int offset = 1,
                [Description("Most lines to read. Default 2000.")] int limit = DefaultReadLines,
                [Description("For a PDF: the pages to look at, such as 12-20 or 3,7-9. Default: all of them.")] string? pages = null,
                CancellationToken ct = default) =>
                await ReadAsync(context, sandbox, models, path, offset, limit, pages, ct),
            "read",
            "Read a file in the workspace. Text comes back as numbered lines; an image or PDF comes back " +
            "for you to look at, when the current model can see it. Look at a long PDF a few pages at a time."),

        AIFunctionFactory.Create(
            async (
                [Description("File path, relative to /work.")] string path,
                [Description("The whole new content of the file.")] string content,
                CancellationToken ct = default) =>
            {
                await writes.WaitAsync(ct);
                try
                {
                    await sandbox.WriteFileAsync(path, content, ct);
                }
                finally
                {
                    writes.Release();
                }
                return $"Wrote {content.Length:N0} characters to {path}.";
            },
            "write",
            "Create or replace a file in the workspace, creating its directories."),

        AIFunctionFactory.Create(
            async (
                [Description("File path, relative to /work.")] string path,
                [Description("Exact text to replace; must occur exactly once in the file.")] string old_text,
                [Description("Replacement text.")] string new_text,
                CancellationToken ct = default) =>
            {
                await writes.WaitAsync(ct);
                try
                {
                    var text = await sandbox.ReadFileAsync(path, ct) ?? throw new SandboxException($"'{path}' does not exist.");
                    await sandbox.WriteFileAsync(path, Edit(path, text, old_text, new_text), ct);
                }
                finally
                {
                    writes.Release();
                }
                return $"Edited {path}.";
            },
            "edit",
            "Replace one exact piece of text in a workspace file."),
    ];
    }

    /// <summary>
    /// A file as the model gets it: numbered lines for text, and for an image or a PDF the file
    /// itself, when the session's model can be shown it.
    /// </summary>
    private static async Task<string> ReadAsync(
        AIFunctionArguments context, ISandbox sandbox, IModelCatalog? models, string path, int offset, int limit,
        string? pages, CancellationToken ct)
    {
        var kind = FileMedia.Kind(await HeadAsync(sandbox, path, ct));
        if (kind is null)
            return Read(path, await sandbox.ReadFileAsync(path, ct) ?? throw new SandboxException($"'{path}' does not exist."), offset, limit);

        var pdf = kind == "pdf";
        var mediaType = FileMedia.MediaType(kind);
        var session = ToolSet.TrySessionOf(context);
        var model = session is null ? null : models?.Find(session.Model);
        if (!FileMedia.CanTake(model, mediaType))
            // A model that cannot be shown it is told so without the file loaded: what it is, how
            // big it is, and what to switch to. A PDF's page count is not read either.
            return FileMedia.CannotSee(path, kind, await SizeAsync(sandbox, path, ct), null, model?.Name ?? session?.Model ?? "?");

        if (pdf)
            return await ReadPdfAsync(context, sandbox, model!, path, pages, ct);

        var bytes = await ReadCappedAsync(sandbox, path, FileMedia.MaxImageBytes, ct);
        if (bytes is null)
            return FileMedia.TooLarge(path, kind, await SizeAsync(sandbox, path, ct), FileMedia.MaxImageBytes);
        var details = new List<string> { $"image {path}", FileMedia.Label(kind) };
        if (FileMedia.Dimensions(kind, bytes) is { } size)
        {
            if (size.Width > FileMedia.MaxImageSide || size.Height > FileMedia.MaxImageSide)
                return FileMedia.TooBig(path, kind, $"{size.Width}x{size.Height}");
            details.Add($"{size.Width}x{size.Height}");
        }
        ToolSet.Attach(context, [new ToolAttachment(mediaType, bytes, FileMedia.Estimate(mediaType, bytes), path)]);
        return $"[{string.Join(", ", details)}, {FileMedia.Size(bytes.Length)}, attached]";
    }

    /// <summary>
    /// A PDF for the model to look at: all of it, or the pages asked for, taken out in the sandbox.
    /// One that would fill too much of the model's context goes back as its page count instead.
    /// </summary>
    private static async Task<string> ReadPdfAsync(
        AIFunctionArguments context, ISandbox sandbox, ModelEntry model, string path, string? pages, CancellationToken ct)
    {
        var most = FileMedia.MostPages(model);
        byte[]? bytes;
        string what;
        int shown;
        if (string.IsNullOrWhiteSpace(pages))
        {
            bytes = await ReadCappedAsync(sandbox, path, FileMedia.MaxPdfBytes, ct);
            if (bytes is null)
                return FileMedia.TooLarge(path, "pdf", await SizeAsync(sandbox, path, ct), FileMedia.MaxPdfBytes);
            shown = await PypdfCountAsync(sandbox, path, ct) ?? FileMedia.PageCount(bytes);
            if (shown > most)
                return FileMedia.TooManyPages(path, shown, most);
            what = $"{shown.ToString("N0", CultureInfo.InvariantCulture)} pages";
        }
        else
        {
            var count = await PypdfCountAsync(sandbox, path, ct)
                ?? throw new SandboxException($"pypdf could not open '{path}', so its pages can't be read separately.");
            var wanted = FileMedia.Pages(pages, count);
            shown = wanted.Count;
            if (shown > most)
                return FileMedia.TooManyPages(path, shown, most, count);
            bytes = await TakePagesAsync(sandbox, path, wanted, ct);
            if (bytes is null)
                return $"Pages {pages.Trim()} of {path} are over the {FileMedia.MaxPdfBytes / (1024 * 1024)} MB limit for sending. " +
                    "Read fewer at a time, or render them to smaller images with pypdfium2 in the shell and read those.";
            what = $"pages {FileMedia.Ranges(wanted)} of {count.ToString("N0", CultureInfo.InvariantCulture)}";
        }

        ToolSet.Attach(context, [new ToolAttachment(FileMedia.PdfMediaType, bytes, FileMedia.Estimate(FileMedia.PdfMediaType, bytes, shown), path)]);
        return $"[pdf {path}, PDF, {what}, {FileMedia.Size(bytes.Length)}, attached]";
    }

    /// <summary>
    /// The PDF's page count from pypdf in the sandbox, which reads pages an object stream hides from
    /// a byte scan; null when the sandbox cannot answer (no pypdf, a bad file, a failed command).
    /// </summary>
    private static async Task<int?> PypdfCountAsync(ISandbox sandbox, string path, CancellationToken ct)
    {
        var result = await sandbox.ExecAsync(
            $"python3 -c 'import sys,pypdf; print(len(pypdf.PdfReader(sys.argv[1]).pages))' {Quoted(path)}", null, 30, ct);
        return result.ExitCode == 0 && int.TryParse(result.Stdout.Trim(), out var pages) ? pages : null;
    }

    /// <summary>Those pages as a PDF of their own, or null when it is over the size limit.</summary>
    private static async Task<byte[]?> TakePagesAsync(ISandbox sandbox, string path, IReadOnlyList<int> pages, CancellationToken ct)
    {
        var part = $".out/pages-{Guid.NewGuid():N}.pdf";
        try
        {
            var result = await sandbox.ExecAsync(
                "mkdir -p .out && python3 -c 'import sys,pypdf; r=pypdf.PdfReader(sys.argv[1]); w=pypdf.PdfWriter(); " +
                $"[w.add_page(r.pages[int(n)-1]) for n in sys.argv[3].split(\",\")]; w.write(sys.argv[2])' {Quoted(path)} {part} {string.Join(',', pages)}",
                null, 60, ct);
            if (result.ExitCode != 0)
                throw new SandboxException($"pypdf could not take those pages out of '{path}': {result.Stderr.Trim().Split('\n')[^1]}");
            return await ReadCappedAsync(sandbox, part, FileMedia.MaxPdfBytes, ct);
        }
        finally
        {
            await sandbox.ExecAsync($"rm -f {part}", null, 30, CancellationToken.None);
        }
    }

    /// <summary>The path as one bash word: single quotes around it, any quote inside closed, escaped and reopened.</summary>
    private static string Quoted(string path) => "'" + path.Replace("'", "'\\''") + "'";

    /// <summary>The file's first bytes, or nothing at all when it does not exist; a huge file stops here.</summary>
    private static async Task<byte[]> HeadAsync(ISandbox sandbox, string path, CancellationToken ct)
    {
        await using var stream = await sandbox.OpenReadAsync(path, ct)
            ?? throw new SandboxException($"'{path}' does not exist.");
        var head = new byte[FileMedia.HeadBytes];
        var read = 0;
        while (read < head.Length)
        {
            var got = await stream.ReadAsync(head.AsMemory(read), ct);
            if (got == 0)
                break;
            read += got;
        }
        return head.AsSpan(0, read).ToArray();
    }

    /// <summary>
    /// The file's bytes for sending, or null when it is over <paramref name="cap"/>: the stream stops
    /// at the cap, so an enormous file is read only far enough to know it is.
    /// </summary>
    private static async Task<byte[]?> ReadCappedAsync(ISandbox sandbox, string path, int cap, CancellationToken ct)
    {
        await using var stream = await sandbox.OpenReadAsync(path, ct)
            ?? throw new SandboxException($"'{path}' does not exist.");
        var chunk = new byte[Math.Min(cap + 1, 64 * 1024)];
        var bytes = new MemoryStream();
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            bytes.Write(chunk, 0, read);
            if (bytes.Length > cap)
                return null;
        }
        return bytes.ToArray();
    }

    /// <summary>The file's size as the workspace lists it, for a file too large to send.</summary>
    private static async Task<long> SizeAsync(ISandbox sandbox, string path, CancellationToken ct)
    {
        var split = path.LastIndexOf('/');
        var entries = await sandbox.ListAsync(split < 0 ? "." : path[..split], ct);
        return entries.FirstOrDefault(e => e.Name == (split < 0 ? path : path[(split + 1)..]))?.Size ?? 0;
    }

    internal static string Shell(ExecResult result, int timeoutSeconds)
    {
        var text = new StringBuilder();
        text.AppendLine(result.TimedOut
            ? $"timed out after {timeoutSeconds} seconds; the command was killed"
            : $"exit code: {result.ExitCode}");
        if (result.Stdout.Length > 0)
            text.AppendLine("stdout:").AppendLine(result.Stdout.TrimEnd('\n'));
        if (result.Stderr.Length > 0)
            text.AppendLine("stderr:").AppendLine(result.Stderr.TrimEnd('\n'));
        return text.ToString().TrimEnd();
    }

    internal static string Read(string path, string text, int offset, int limit)
    {
        if (text.Length == 0)
            return $"({path} is empty)";

        var lines = text.Split('\n');
        if (lines[^1].Length == 0)
            lines = lines[..^1];
        var first = Math.Max(1, offset);
        if (first > lines.Length)
            throw new SandboxException($"offset {offset} is past the end of {path}, which has {lines.Length} lines.");
        var last = Math.Min(lines.Length, first - 1 + Math.Max(1, limit));

        var result = new StringBuilder();
        for (var n = first; n <= last; n++)
        {
            var line = lines[n - 1].TrimEnd('\r');
            if (line.Length > MaxLineLength)
                line = line[..MaxLineLength] + " [line cut]";
            if (n > first && result.Length + line.Length > MaxReadChars)
            {
                last = n - 1;
                break;
            }
            // '\n', not AppendLine: the same text on every platform (a Windows host gave "\r\n").
            result.Append(n.ToString().PadLeft(6)).Append('\t').Append(line).Append('\n');
        }
        if (first > 1 || last < lines.Length)
            result.Append($"(lines {first}-{last} of {lines.Length})\n");
        return result.ToString().TrimEnd();
    }

    internal static string Edit(string path, string text, string oldText, string newText)
    {
        if (oldText.Length == 0)
            throw new SandboxException("old_text is empty.");
        var first = text.IndexOf(oldText, StringComparison.Ordinal);
        if (first < 0)
            throw new SandboxException($"old_text was not found in {path}.");
        if (text.IndexOf(oldText, first + 1, StringComparison.Ordinal) >= 0)
            throw new SandboxException($"old_text occurs more than once in {path}; include more of the surrounding text.");
        return string.Concat(text.AsSpan(0, first), newText, text.AsSpan(first + oldText.Length));
    }
}

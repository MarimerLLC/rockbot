using System.Security.Cryptography;
using System.Text;
using MiniRockBot.Sandbox;

// Runs inside the sandbox container: exec and file operations on the workspace, for the kernel.
var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddSingleton(sp => SandboxSettings.From(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<CommandRunner>();

var app = builder.Build();
var settings = app.Services.GetRequiredService<SandboxSettings>();
Directory.CreateDirectory(settings.Root);

var expected = Encoding.UTF8.GetBytes($"Bearer {settings.Token}");
var expectedBridge = settings.BridgeToken is { Length: > 0 } bridgeToken ? Encoding.UTF8.GetBytes($"Bearer {bridgeToken}") : null;
app.Use(async (context, next) =>
{
    if (context.Request.Path == "/health")
    {
        await next(context);
        return;
    }
    var given = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
    if (CryptographicOperations.FixedTimeEquals(given, expected))
    {
        await next(context);
        return;
    }
    // The bridge moves files for MCP servers: it reads any workspace file and writes under inbox/ only.
    if (expectedBridge is not null && CryptographicOperations.FixedTimeEquals(given, expectedBridge))
    {
        var request = context.Request;
        var allowed = (HttpMethods.IsGet(request.Method) && request.Path == "/files/raw")
            || (HttpMethods.IsPut(request.Method) && request.Path == "/files"
                && WorkspacePath.Resolve(settings.Root, request.Query["path"]) is { } target
                && target.StartsWith(Path.Combine(settings.Root, "inbox") + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        if (allowed)
            await next(context);
        else
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
});

app.MapGet("/health", () => "ok");

app.MapPost("/exec", async (ExecRequest request, CommandRunner runner, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Command))
        return Results.Text("command is required.", statusCode: 400);
    var cwd = WorkspacePath.Resolve(settings.Root, request.Cwd, allowRoot: true);
    if (cwd is null)
        return Results.Text($"cwd '{request.Cwd}' is outside the workspace or passes through a link.", statusCode: 400);
    if (!Directory.Exists(cwd))
        return Results.Text($"cwd '{request.Cwd}' is not a directory.", statusCode: 400);
    return Results.Ok(await runner.RunAsync(request, cwd, ct));
});

app.MapGet("/files", async (string? path, CancellationToken ct) =>
{
    var full = WorkspacePath.Resolve(settings.Root, path);
    if (full is null)
        return Refused(path);
    if (Directory.Exists(full))
        return Results.Text($"'{path}' is a directory.", statusCode: 400);
    if (!File.Exists(full))
        return Results.Text($"'{path}' does not exist.", statusCode: 404);
    if (new FileInfo(full).Length > SandboxSettings.MaxFileBytes)
        return Results.Text($"'{path}' is larger than {SandboxSettings.MaxFileBytes:N0} bytes.", statusCode: 413);
    return Results.Text(await File.ReadAllTextAsync(full, ct), "text/plain; charset=utf-8");
});

// The file's bytes as stored, for a download (a PDF or a Word document the agent made).
app.MapGet("/files/raw", (string? path) =>
{
    var full = WorkspacePath.Resolve(settings.Root, path);
    if (full is null)
        return Refused(path);
    if (Directory.Exists(full))
        return Results.Text($"'{path}' is a directory.", statusCode: 400);
    if (!File.Exists(full))
        return Results.Text($"'{path}' does not exist.", statusCode: 404);
    if (new FileInfo(full).Length > SandboxSettings.MaxDownloadBytes)
        return Results.Text($"'{path}' is larger than {SandboxSettings.MaxDownloadBytes:N0} bytes.", statusCode: 413);
    return Results.File(full, "application/octet-stream");
});

app.MapPut("/files", async (string? path, HttpRequest request, CancellationToken ct) =>
{
    var full = WorkspacePath.Resolve(settings.Root, path);
    if (full is null)
        return Refused(path);
    if (Directory.Exists(full))
        return Results.Text($"'{path}' is a directory.", statusCode: 400);
    // Files the bridge saves from MCP servers can be large; Kestrel's default stops at about 28 MiB.
    if (request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        limit.MaxRequestBodySize = SandboxSettings.MaxDownloadBytes;
    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
    // The body's bytes as sent: UTF-8 text from write and edit, or binary such as an MCP image.
    // Written beside the file and moved into place, so an aborted upload leaves the old file whole.
    var temp = Path.Combine(Path.GetDirectoryName(full)!, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
    try
    {
        await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await request.Body.CopyToAsync(file, ct);
        File.Move(temp, full, overwrite: true);
    }
    finally
    {
        File.Delete(temp);
    }
    return Results.NoContent();
});

app.MapPost("/files/append", async (string? path, HttpRequest request, CancellationToken ct) =>
{
    var full = WorkspacePath.Resolve(settings.Root, path);
    if (full is null)
        return Refused(path);
    if (Directory.Exists(full))
        return Results.Text($"'{path}' is a directory.", statusCode: 400);
    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
    using var reader = new StreamReader(request.Body, Encoding.UTF8);
    await File.AppendAllTextAsync(full, await reader.ReadToEndAsync(ct), new UTF8Encoding(false), ct);
    return Results.NoContent();
});

app.MapGet("/files/list", (string? path) =>
{
    var full = WorkspacePath.Resolve(settings.Root, path, allowRoot: true);
    if (full is null)
        return Refused(path);
    if (!Directory.Exists(full))
        return Results.Text($"'{path}' is not a directory.", statusCode: 404);
    var entries = new DirectoryInfo(full).EnumerateFileSystemInfos()
        .OrderBy(e => e.Name, StringComparer.Ordinal)
        // A link's size and time would describe its target, which may be outside the workspace.
        .Select(e => e.LinkTarget is not null
            ? new ListEntry(e.Name, e is DirectoryInfo, null, null)
            : new ListEntry(e.Name, e is DirectoryInfo, e is FileInfo f ? f.Length : null, e.LastWriteTimeUtc));
    return Results.Ok(entries);
});

app.Run();

static IResult Refused(string? path) =>
    Results.Text($"'{path}' is outside the workspace or passes through a link.", statusCode: 400);

/// <summary>Entry point, visible to the tests.</summary>
public partial class Program;

/// <summary>One directory entry from <c>GET /files/list</c>; <paramref name="Size"/> is null for a directory.</summary>
public sealed record ListEntry(string Name, bool Directory, long? Size, DateTime? Modified);

/// <summary>Sandbox settings, from the <c>Sandbox</c> configuration section (env <c>Sandbox__Token</c> and so on).</summary>
internal sealed class SandboxSettings
{
    public const long MaxFileBytes = 8 * 1024 * 1024;

    /// <summary>Largest file read or written whole as bytes: the largest file OneDrive's server stages, with room to spare.</summary>
    public const long MaxDownloadBytes = 300 * 1024 * 1024;

    public required string Root { get; init; }

    public required string Token { get; init; }

    /// <summary>The bridge's token (<c>Sandbox:BridgeToken</c>): read any file, write under <c>inbox/</c>. Optional.</summary>
    public string? BridgeToken { get; init; }

    public required string Shell { get; init; }

    public static SandboxSettings From(IConfiguration configuration)
    {
        var token = configuration["Sandbox:Token"];
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("Sandbox:Token is not set.");
        var bridgeToken = configuration["Sandbox:BridgeToken"];
        if (bridgeToken == token)
            throw new InvalidOperationException("Sandbox:BridgeToken must differ from Sandbox:Token.");
        return new SandboxSettings
        {
            Root = Path.GetFullPath(configuration["Sandbox:Root"] ?? "/work"),
            Token = token,
            BridgeToken = string.IsNullOrWhiteSpace(bridgeToken) ? null : bridgeToken,
            Shell = configuration["Sandbox:Shell"] ?? "bash",
        };
    }
}

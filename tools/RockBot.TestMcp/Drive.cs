using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace RockBot.TestMcp;

/// <summary>
/// A read-only test drive: the files under <c>Drive/</c> (made by <c>Drive/make-files.py</c>), served
/// the way MarimerLLC/onedrive-mcp serves them. <c>download_file</c> in <c>stash</c> mode stages the
/// file and returns an <c>attachmentId</c>, which the bridge fetches from <c>GET /attachments/{id}</c>
/// and drops with <c>DELETE</c>, so scenarios can read real Office files end to end (#978).
/// </summary>
internal sealed class Drive
{
    private readonly ConcurrentDictionary<string, string> _staged = new(StringComparer.Ordinal);

    public string Root { get; } = Path.Combine(AppContext.BaseDirectory, "Drive");

    /// <summary>Every file, as a drive path such as <c>/Falcon/Q3 sales.xlsx</c>.</summary>
    public IEnumerable<FileInfo> Files() =>
        Directory.Exists(Root)
            ? new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Where(f => f.Extension != ".py")
            : [];

    public string PathOf(FileInfo file) => "/" + Path.GetRelativePath(Root, file.FullName).Replace('\\', '/');

    public FileInfo? Find(string path)
    {
        var wanted = "/" + path.Replace('\\', '/').Trim().Trim('/');
        return Files().FirstOrDefault(f => string.Equals(PathOf(f), wanted, StringComparison.OrdinalIgnoreCase));
    }

    public string Stage(FileInfo file)
    {
        var id = Guid.NewGuid().ToString("N");
        _staged[id] = file.FullName;
        return id;
    }

    public string? Staged(string id) => _staged.TryGetValue(id, out var path) ? path : null;

    public bool Drop(string id) => _staged.TryRemove(id, out _);
}

[McpServerToolType]
internal sealed class DriveTools(Drive drive)
{
    private const string PathDescription = "Path from the drive's root, such as /Falcon or /Falcon/Q3 sales.xlsx.";

    [McpServerTool(Name = "list_folder", ReadOnly = true), Description("List a folder in the drive: its files and folders, with sizes.")]
    public string ListFolder([Description(PathDescription)] string path = "/")
    {
        var folder = "/" + path.Replace('\\', '/').Trim().Trim('/');
        var prefix = folder == "/" ? "/" : folder + "/";
        var entries = drive.Files()
            .Select(f => (File: f, Path: drive.PathOf(f)))
            .Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Path[prefix.Length..].Split('/') is { Length: > 1 } parts
                ? new { name = parts[0], folder = true, size = (long?)null }
                : new { name = f.Path[prefix.Length..], folder = false, size = (long?)f.File.Length })
            .DistinctBy(e => e.name)
            .OrderBy(e => e.name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (entries.Count == 0)
            throw new McpException($"No folder '{folder}' in the drive.");
        return JsonSerializer.Serialize(new { path = folder, items = entries });
    }

    [McpServerTool(Name = "search", ReadOnly = true), Description("Find files in the drive whose name contains the query.")]
    public string Search([Description("Part of a file name.")] string query) =>
        JsonSerializer.Serialize(drive.Files()
            .Where(f => f.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(f => new { name = f.Name, path = drive.PathOf(f), size = f.Length }));

    [McpServerTool(Name = "download_file", ReadOnly = true, Idempotent = true),
     Description("Downloads a file from the drive for the host to save; the file's bytes do not enter your context. " +
         "Use it for any file you need as a file, including Word, Excel, PowerPoint and PDF. 'mode': 'stash' stages it " +
         "on this server and returns an attachmentId to fetch from GET /attachments/{id}.")]
    public string DownloadFile([Description(PathDescription)] string path, [Description("'stash'.")] string mode = "stash")
    {
        if (!string.Equals(mode, "stash", StringComparison.OrdinalIgnoreCase))
            throw new McpException("This test drive only supports mode 'stash'.");
        var file = drive.Find(path) ?? throw new McpException($"No file '{path}' in the drive.");
        return JsonSerializer.Serialize(new
        {
            name = file.Name,
            path = drive.PathOf(file),
            size = file.Length,
            attachmentId = drive.Stage(file),
            note = "Fetch the bytes from GET /attachments/{attachmentId}, then DELETE it.",
        });
    }
}

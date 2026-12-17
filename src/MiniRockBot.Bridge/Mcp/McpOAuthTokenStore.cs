// Ported from MarimerLLC/rockbot src/RockBot.Agent/McpBridge/Auth/McpOAuthTokenStore.cs at dee954a.
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Authentication;

namespace MiniRockBot.Bridge.Mcp;

/// <summary>
/// Durable OAuth tokens for the MCP servers the user signed in to: one file per server, so the
/// bridge refreshes after a restart without asking the user again. The SDK's OAuth client reads
/// and writes them through the <see cref="ITokenCache"/> each server's transport is given.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>Keyed by server and client, not by name</b> (lesson 15). Renaming the entry or
///   changing its tool filters keeps the sign-in; another server or client starts over.</item>
///   <item><b>Secret.</b> A file holds a refresh token and maybe a registered client's secret. It
///   is owner-only from the moment it exists, and never logged.</item>
///   <item><b>On disk before memory</b>, through a temporary file renamed over the old one.</item>
///   <item><b>Unreadable is signed out.</b> A file that can't be read is copied aside as
///   <c>.corrupt</c> and the server needs a new sign-in.</item>
/// </list>
/// </remarks>
internal sealed class McpOAuthTokenStore(string directory, ILogger logger)
{
    internal const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    public string Directory => directory;

    /// <summary>The durable cache for a server's normal connections.</summary>
    public ITokenCache CacheFor(McpServerSettings settings) => SlotFor(settings);

    /// <summary>
    /// A cache for a sign-in the user started: it reports no tokens until the sign-in stores its
    /// own, so the SDK runs the whole authorization rather than reusing the old one, and what the
    /// sign-in stores replaces the old tokens for every later connection (lesson 14).
    /// </summary>
    public ITokenCache FreshCacheFor(McpServerSettings settings) => new FreshView(SlotFor(settings));

    public async Task<bool> HasTokensAsync(McpServerSettings settings, CancellationToken ct = default) =>
        await SlotFor(settings).GetTokensAsync(ct) is not null;

    /// <summary>Deletes the server's tokens: the user signed out.</summary>
    public Task ForgetAsync(McpServerSettings settings, CancellationToken ct = default) => SlotFor(settings).ForgetAsync(ct);

    /// <summary>
    /// The file name: a hash, since a URL can't be a file name and the name must not reveal which
    /// servers the user signs in to.
    /// </summary>
    internal static string KeyFor(McpServerSettings settings) =>
        McpServerSettings.Hash($"{NormalizeUrl(settings.Url!)}\n{settings.OAuth.ClientIdentity()}")[..32];

    /// <summary>The same server however its URL is written: case of scheme and host, a trailing slash.</summary>
    internal static string NormalizeUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return url.Trim();
        var path = uri.AbsolutePath.TrimEnd('/');
        return $"{uri.Scheme}://{uri.Authority.ToLowerInvariant()}{path}{uri.Query}";
    }

    private Slot SlotFor(McpServerSettings settings) =>
        _slots.GetOrAdd(KeyFor(settings), key => new Slot(Path.Combine(directory, key + ".json"), settings.Url!, logger));

    /// <summary>One server's tokens: read from disk once, then served from memory.</summary>
    private sealed class Slot(string path, string serverUrl, ILogger logger) : ITokenCache
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private TokenContainer? _tokens;
        private bool _loaded;

        public async ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
        {
            // Called on every request, concurrently: only the first read takes the lock.
            if (Volatile.Read(ref _loaded))
                return _tokens;

            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (!_loaded)
                {
                    _tokens = Load();
                    Volatile.Write(ref _loaded, true);
                }
                return _tokens;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                // On disk first, so memory never claims a sign-in a restart would lose.
                Write(tokens);
                _tokens = tokens;
                Volatile.Write(ref _loaded, true);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task ForgetAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                File.Delete(path);
                _tokens = null;
                Volatile.Write(ref _loaded, true);
            }
            finally
            {
                _gate.Release();
            }
        }

        private TokenContainer? Load()
        {
            if (!File.Exists(path))
                return null;

            try
            {
                var file = JsonSerializer.Deserialize<TokenFile>(File.ReadAllText(path), JsonOptions);
                if (file?.Version > CurrentVersion)
                    logger.LogWarning("MCP OAuth token file {Path} is version {Version}, newer than this build's {Current}; reading it as is",
                        path, file.Version, CurrentVersion);
                return file?.Tokens is { AccessToken.Length: > 0 } tokens ? tokens : null;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // The server needs a new sign-in; the file is kept for a person to look at.
                logger.LogError("MCP OAuth token file {Path} for {Server} could not be read ({Error}); the server needs a new sign-in",
                    path, serverUrl, ex.Message);
                try { File.Copy(path, path + ".corrupt", overwrite: true); } catch { /* Best effort. */ }
                return null;
            }
        }

        private void Write(TokenContainer tokens)
        {
            var dir = Path.GetDirectoryName(path)!;
            if (!System.IO.Directory.Exists(dir))
            {
                if (OperatingSystem.IsWindows())
                    System.IO.Directory.CreateDirectory(dir);
                else
                    System.IO.Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var json = JsonSerializer.Serialize(new TokenFile { Version = CurrentVersion, ServerUrl = serverUrl, Tokens = tokens }, JsonOptions);
            var temp = path + ".tmp";

            // Owner-only from the moment it exists, not after a chmod.
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                writer.Write(json);

            File.Move(temp, path, overwrite: true);
        }
    }

    /// <summary>See <see cref="FreshCacheFor"/>.</summary>
    private sealed class FreshView(Slot slot) : ITokenCache
    {
        private volatile bool _stored;

        public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken) =>
            _stored ? slot.GetTokensAsync(cancellationToken) : ValueTask.FromResult<TokenContainer?>(null);

        public async ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
        {
            await slot.StoreTokensAsync(tokens, cancellationToken);
            _stored = true;
        }
    }

    private sealed class TokenFile
    {
        public int Version { get; set; }

        /// <summary>The server the tokens are for, so a person can tell the files apart.</summary>
        public string? ServerUrl { get; set; }

        public TokenContainer? Tokens { get; set; }
    }
}

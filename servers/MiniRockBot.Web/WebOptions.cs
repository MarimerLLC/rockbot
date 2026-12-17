namespace MiniRockBot.Web;

/// <summary>Settings for the web server, bound from the <c>Web</c> configuration section.</summary>
public sealed class WebOptions
{
    /// <summary>
    /// The key callers send as <c>Authorization: Bearer &lt;key&gt;</c> on <c>/mcp</c>. Empty
    /// means no key is asked for; set one anywhere other than a private test network.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>Brave Search API key. Without one, <c>web_search</c> says search isn't set up.</summary>
    public string? BraveApiKey { get; set; }

    /// <summary>Results when the caller asks for no particular number. Defaults to 10; at most 20.</summary>
    public int MaxSearchResults { get; set; } = 10;

    /// <summary>
    /// Least time between the starts of two searches, in milliseconds. Searches also run one at a
    /// time, because the quota is the key's. Defaults to 1100, just over Brave's base 1 per second.
    /// </summary>
    public int SearchMinIntervalMs { get; set; } = 1100;

    /// <summary>Retries after HTTP 429 or 503 from the search provider. Defaults to 3.</summary>
    public int SearchMaxRetries { get; set; } = 3;

    /// <summary>First retry wait without a <c>Retry-After</c>, doubled each retry. Defaults to 1000 ms.</summary>
    public int SearchRetryBaseDelayMs { get; set; } = 1000;

    /// <summary>Longest wait before one retry, <c>Retry-After</c> included. Defaults to 8000 ms.</summary>
    public int SearchRetryMaxDelayMs { get; set; } = 8000;

    /// <summary>Largest response <c>web_fetch</c> reads, in bytes. Defaults to 25 MiB.</summary>
    public long MaxDownloadBytes { get; set; } = 25 * 1024 * 1024;

    /// <summary>How long a plain HTTP fetch may take, in seconds. Defaults to 30.</summary>
    public int FetchTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Readable characters below which a fetched page counts as a possible shell (a consent wall,
    /// a JavaScript loader) rather than content. Defaults to 200.
    /// </summary>
    public int ShellMinContentChars { get; set; } = 200;

    /// <summary>
    /// Lets fetches and rendered pages reach loopback, private and link-local addresses. Off in
    /// production, so a page can't be used to reach the cluster; only for tests against a local server.
    /// </summary>
    public bool AllowPrivateNetworks { get; set; }

    /// <summary>The headless browser that shells and refused fetches are retried in.</summary>
    public BrowserOptions Browser { get; set; } = new();
}

/// <summary>Settings for the headless browser.</summary>
public sealed class BrowserOptions
{
    /// <summary>Whether pages may be rendered in Chromium at all. Defaults to true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Pages rendered at once. Each holds a Chromium renderer, so keep it small. Defaults to 2.</summary>
    public int MaxConcurrency { get; set; } = 2;

    /// <summary>How long one page may take to render, in milliseconds. Defaults to 30000.</summary>
    public int TimeoutMs { get; set; } = 30_000;

    /// <summary>
    /// How long to wait for the network to go quiet after load (and again after dismissing a
    /// consent banner), in milliseconds. Pages that never go quiet are read anyway. Defaults to 5000.
    /// </summary>
    public int SettleMs { get; set; } = 5_000;
}

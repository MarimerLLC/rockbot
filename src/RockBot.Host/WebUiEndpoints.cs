namespace RockBot.Host;

/// <summary>
/// The browser client (<c>ui/</c>, embedded): a page, its script, its styles and RockBot's mark. They are served
/// without the access token because they hold no data; every call they make asks for it.
/// </summary>
public static class WebUiEndpoints
{
    private static readonly Dictionary<string, (string Resource, string ContentType)> Files = new(StringComparer.Ordinal)
    {
        ["/"] = ("ui/index.html", "text/html; charset=utf-8"),
        ["/ui/app.js"] = ("ui/app.js", "text/javascript; charset=utf-8"),
        ["/ui/app.css"] = ("ui/app.css", "text/css; charset=utf-8"),
        ["/ui/rockbot-mark-64.png"] = ("ui/rockbot-mark-64.png", "image/png"),
        ["/ui/rockbot-mark-128.png"] = ("ui/rockbot-mark-128.png", "image/png"),
        ["/favicon.ico"] = ("ui/favicon.ico", "image/x-icon"),
    };

    /// <summary>The page loads nothing from elsewhere, and nothing may frame it.</summary>
    private const string Policy =
        "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; " +
        "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    /// <summary>True for a request the access-token check lets through: a GET for one of the client's files.</summary>
    public static bool IsPublic(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && Files.ContainsKey(request.Path.Value ?? "");

    public static void MapWebUi(this WebApplication app)
    {
        foreach (var (path, (resource, contentType)) in Files)
        {
            var bytes = Load(resource);
            app.MapGet(path, (HttpContext context) =>
            {
                var headers = context.Response.Headers;
                headers.ContentSecurityPolicy = Policy;
                headers.XContentTypeOptions = "nosniff";
                headers["Referrer-Policy"] = "no-referrer";
                headers.CacheControl = "no-cache";
                return Results.Bytes(bytes, contentType);
            });
        }
    }

    private static byte[] Load(string resource)
    {
        using var stream = typeof(WebUiEndpoints).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The web client's {resource} is not embedded.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}

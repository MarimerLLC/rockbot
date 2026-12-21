// Ported from MarimerLLC/rockbot src/RockBot.Host/FoundryDecisionService.cs at 3b4e6376.
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace RockBot.Bridge;

/// <summary>
/// The decision model (Microsoft-Decision-1 on Foundry, the systemone API): a cheap model that
/// answers a bounded question about some text with a label and how sure it is. Nothing is asked
/// until <see cref="Endpoint"/>, <see cref="ApiKey"/> and <see cref="Deployment"/> are all set.
/// </summary>
public sealed class DecisionSettings
{
    /// <summary>The Foundry resource endpoint, e.g. <c>https://my-resource.services.ai.azure.com</c>.</summary>
    public string? Endpoint { get; set; }

    /// <summary>Sent as the <c>api-key</c> header.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The deployment name of Microsoft-Decision-1.</summary>
    public string? Deployment { get; set; }

    public string Path { get; set; } = "/providers/microsoft/v1/systemone";

    public double TimeoutSeconds { get; set; } = 10;

    /// <summary>USD per million input tokens, for the usage the Host records; output is free.</summary>
    public double InputPricePerMillion { get; set; } = 0.042;

    /// <summary>Longest state asked about; a longer one is not cut short but answered unsure.</summary>
    public int MaxStateChars { get; set; } = 100_000;

    internal bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Deployment);
}

public sealed record DecideRequest(string? Question, List<string>? Labels, string? State, string? Session, string? Run);

/// <summary>
/// The answer: a label and its confidence (0 to 1). When the model could not answer (not set up,
/// failed, too much state) <see cref="Label"/> is null, <see cref="Confidence"/> 0 and
/// <see cref="Reason"/> says why: the caller goes on as if unsure, never fails.
/// </summary>
public sealed record DecideResult(string? Label, double Confidence, Dictionary<string, double>? Probabilities = null, string? Reason = null);

/// <summary>Asks the decision model with the bridge's key and tells the Host what it cost.</summary>
public sealed class DecisionModel(IOptionsMonitor<BridgeOptions> options, IHttpClientFactory clients, ILogger<DecisionModel> logger)
{
    public const string HttpClientName = "decision";

    /// <summary>The alias its usage is recorded under.</summary>
    public const string Alias = "decide";

    private const string QuestionName = "answer";

    public async Task<DecideResult> DecideAsync(DecideRequest request, CancellationToken ct)
    {
        var settings = options.CurrentValue.Decision;
        if (!settings.IsConfigured)
            return Unsure("no decision model is configured");
        var state = request.State ?? "";
        if (state.Length > settings.MaxStateChars)
            return Unsure($"the state is {state.Length:N0} characters, more than the {settings.MaxStateChars:N0} the decision model is asked about");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(0.5, settings.TimeoutSeconds)));
        // StringContent, not JsonContent: systemone refuses a request without Content-Length.
        using var message = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint!.TrimEnd('/') + "/" + settings.Path.TrimStart('/'))
        {
            Content = new StringContent(Body(settings.Deployment!, request.Question!, request.Labels!, state).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Add("api-key", settings.ApiKey);
        string body;
        try
        {
            using var response = await clients.CreateClient(HttpClientName).SendAsync(message, timeout.Token);
            body = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("The decision model answered HTTP {Status}: {Body}", (int)response.StatusCode, body.Length > 1000 ? body[..1000] : body);
                return Unsure($"the decision model answered HTTP {(int)response.StatusCode}");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Unsure($"the decision model took longer than {settings.TimeoutSeconds} s");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "The decision model could not be reached");
            return Unsure("the decision model could not be reached");
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            root = null;
        }
        if (root?["usage"]?["input_tokens"] is JsonValue tokens && tokens.TryGetValue(out long input))
        {
            var output = root["usage"]?["output_tokens"] is JsonValue o && o.TryGetValue(out long n) ? n : 0;
            await RecordAsync(request, input, output, input * settings.InputPricePerMillion / 1_000_000, ct);
        }
        var result = Read(root?["answers"]?[QuestionName], request.Labels!);
        if (result is null)
            logger.LogWarning("The decision model's answer was not understood: {Body}", body.Length > 1000 ? body[..1000] : body);
        return result ?? Unsure("the decision model's answer was not understood");
    }

    /// <summary>
    /// Two labels are a yes/no question (the first is yes); more are a choice among them.
    /// </summary>
    internal static JsonObject Body(string deployment, string question, IReadOnlyList<string> labels, string state)
    {
        var criteria = new JsonObject();
        if (labels.Count == 2)
        {
            criteria["true"] = labels[0];
            criteria["false"] = labels[1];
        }
        else
        {
            foreach (var label in labels)
                criteria[label] = label;
        }
        return new JsonObject
        {
            ["model"] = deployment,
            ["state"] = state,
            ["questions"] = new JsonObject
            {
                [QuestionName] = new JsonObject { ["type"] = labels.Count == 2 ? "noul" : "choice", ["instructions"] = question, ["criteria"] = criteria },
            },
        };
    }

    /// <summary>
    /// A noul answer is the probability of yes, so its confidence is how far it leans either way;
    /// a choice answer carries its own. Null when the answer is not one of these.
    /// </summary>
    internal static DecideResult? Read(JsonNode? answer, IReadOnlyList<string> labels)
    {
        if (answer is not JsonObject a)
            return null;
        if (labels.Count == 2)
        {
            if (a["noul"] is not JsonValue v || !v.TryGetValue(out double p) || !double.IsFinite(p))
                return null;
            p = Math.Clamp(p, 0, 1);
            return new DecideResult(p >= 0.5 ? labels[0] : labels[1], Math.Max(p, 1 - p),
                new Dictionary<string, double> { [labels[0]] = p, [labels[1]] = 1 - p });
        }
        if (a["choice"] is not JsonValue c || !c.TryGetValue(out string? choice) || !labels.Contains(choice))
            return null;
        Dictionary<string, double>? probabilities = null;
        if (a["probabilities"] is JsonObject ps)
        {
            probabilities = [];
            foreach (var (label, value) in ps)
                if (value is JsonValue pv && pv.TryGetValue(out double x))
                    probabilities[label] = x;
        }
        var confidence = a["confidence"] is JsonValue cv && cv.TryGetValue(out double cx) ? cx
            : probabilities?.GetValueOrDefault(choice) ?? 0;
        return new DecideResult(choice, Math.Clamp(confidence, 0, 1), probabilities);
    }

    /// <summary>Tells the Host what the call cost; a Host that can't take it costs the answer nothing.</summary>
    private async Task RecordAsync(DecideRequest request, long input, long output, double cost, CancellationToken ct)
    {
        var host = options.CurrentValue.HostUrl;
        if (string.IsNullOrWhiteSpace(host))
            return;
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(host.EndsWith('/') ? host : host + "/"), "internal/usage"))
            {
                Content = JsonContent.Create(new { session = request.Session, run = request.Run, model = Alias, inputTokens = input, outputTokens = output, cost }),
            };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.CurrentValue.HostToken);
            using var response = await clients.CreateClient(HostEvents.HttpClientName).SendAsync(message, ct);
            if (!response.IsSuccessStatusCode)
                logger.LogWarning("The Host did not record a decision's usage: HTTP {Status}", (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "The Host could not be reached to record a decision's usage");
        }
    }

    private readonly SemaphoreSlim _logGate = new(1, 1);

    /// <summary>
    /// Adds a line to <c>decisions.jsonl</c> in the data directory: a record of what was decided,
    /// to set thresholds by. A log that can't be written costs the decision nothing.
    /// </summary>
    public async Task LogAsync(object entry)
    {
        if (JsonSerializer.SerializeToNode(entry) is not JsonObject line)
            return;
        line["at"] = DateTimeOffset.UtcNow;
        await _logGate.WaitAsync();
        try
        {
            var directory = options.CurrentValue.DataDirectory;
            Directory.CreateDirectory(directory);
            await File.AppendAllTextAsync(System.IO.Path.Combine(directory, "decisions.jsonl"), line.ToJsonString() + "\n");
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "A decision could not be logged");
        }
        finally
        {
            _logGate.Release();
        }
    }

    private DecideResult Unsure(string reason)
    {
        logger.LogInformation("A decision was answered unsure: {Reason}", reason);
        return new DecideResult(null, 0, null, reason);
    }
}

public static class DecisionEndpoints
{
    public static IEndpointRouteBuilder MapDecisionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/decide", async (DecideRequest request, DecisionModel model, CancellationToken ct) =>
        {
            var labels = request.Labels ?? [];
            if (string.IsNullOrWhiteSpace(request.Question))
                return Results.Problem("A decision needs a question.", statusCode: StatusCodes.Status400BadRequest);
            if (labels.Count < 2 || labels.Any(string.IsNullOrWhiteSpace) || labels.Distinct(StringComparer.Ordinal).Count() != labels.Count)
                return Results.Problem("A decision needs at least two different labels.", statusCode: StatusCodes.Status400BadRequest);
            return Results.Ok(await model.DecideAsync(request, ct));
        }).RequireCallerToken();
        return app;
    }
}

// Adapted from MarimerLLC/rockbot src/RockBot.Telemetry/ServiceCollectionExtensions.cs at ff6c5cc.
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace RockBot.Telemetry;

/// <summary>The <c>Telemetry</c> configuration section. Off unless <see cref="Enabled"/> is set.</summary>
public sealed class TelemetryOptions
{
    public bool Enabled { get; set; }

    /// <summary>The OTLP gRPC endpoint, e.g. a Grafana Alloy or OpenTelemetry Collector on port 4317.</summary>
    public string OtlpEndpoint { get; set; } = "http://localhost:4317";

    /// <summary>The service name in traces, metrics and logs; each process has its own default (rockbot-host, rockbot-bridge, rockbot-web).</summary>
    public string? ServiceName { get; set; }

    public bool EnableTracing { get; set; } = true;

    public bool EnableMetrics { get; set; } = true;

    public bool EnableLogging { get; set; } = true;
}

public static class TelemetrySetup
{
    /// <summary>
    /// Exports RockBot's own traces and metrics (every <c>RockBot.*</c> source and meter), ASP.NET
    /// Core and HttpClient spans and metrics (so a trace follows a turn from the Host into the bridge
    /// and out to the MCP server), and the logs, over OTLP, when <c>Telemetry:Enabled</c> is true.
    /// </summary>
    public static IHostApplicationBuilder AddRockBotTelemetry(this IHostApplicationBuilder builder, string serviceName)
    {
        var options = builder.Configuration.GetSection("Telemetry").Get<TelemetryOptions>() ?? new TelemetryOptions();
        if (!options.Enabled)
            return builder;

        var endpoint = new Uri(options.OtlpEndpoint);
        // The release version (1.0.0-preview.1), without the source-revision suffix the SDK adds.
        var version = typeof(TelemetrySetup).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        var otel = builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(options.ServiceName ?? serviceName, serviceNamespace: "rockbot", serviceVersion: version));
        if (options.EnableTracing)
        {
            otel.WithTracing(t => t
                .AddSource("RockBot.*")
                // Probes, the notification stream and the clients' polling would bury the runs.
                .AddAspNetCoreInstrumentation(o => o.Filter = http => !Polling(http.Request.Method, http.Request.Path.Value))
                .AddHttpClientInstrumentation(o => o.FilterHttpRequestMessage = r => !Polling(r.Method.Method, r.RequestUri?.AbsolutePath))
                .AddOtlpExporter(o => o.Endpoint = endpoint));
        }
        if (options.EnableMetrics)
        {
            otel.WithMetrics(m => m
                .AddMeter("RockBot.*")
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                // Attaches the trace id to histogram points: click a cost spike in Grafana, get the trace.
                .SetExemplarFilter(ExemplarFilterType.TraceBased)
                .AddOtlpExporter(o => o.Endpoint = endpoint));
        }
        if (options.EnableLogging)
        {
            otel.WithLogging(l => l.AddOtlpExporter(o => o.Endpoint = endpoint), o => o.IncludeFormattedMessage = true);
            // A few lines per HTTP request (every probe and poll) would bury the rest; the spans and metrics have them.
            builder.Logging.AddFilter<OpenTelemetryLoggerProvider>("Microsoft.AspNetCore", LogLevel.Warning);
            builder.Logging.AddFilter<OpenTelemetryLoggerProvider>("System.Net.Http.HttpClient", LogLevel.Warning);
        }
        return builder;
    }

    private static readonly string[] PolledPaths = ["/health", "/agui/notify", "/operations", "/approvals", "/usage", "/agui/threads"];

    /// <summary>A health probe, the notification stream, or a GET the clients repeat every few seconds.</summary>
    private static bool Polling(string method, string? path) =>
        path is not null && (path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/agui/notify", StringComparison.OrdinalIgnoreCase)
            || (method == "GET" && PolledPaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase))));
}

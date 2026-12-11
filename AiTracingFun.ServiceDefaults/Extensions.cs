using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ServiceDiscovery;
using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Microsoft.Extensions.Hosting;

// Adds common Aspire services: service discovery, resilience, health checks, and OpenTelemetry.
// This project should be referenced by each service project in your solution.
// To learn more about using this project, see https://aka.ms/aspire/service-defaults
public static class Extensions
{
    private const string HealthEndpointPath = "/health";
    private const string AlivenessEndpointPath = "/alive";

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.ConfigureOpenTelemetry();

        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();

        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            // Turn on resilience by default
            http.AddStandardResilienceHandler();

            // Turn on service discovery by default
            http.AddServiceDiscovery();
        });

        // Uncomment the following to restrict the allowed schemes for service discovery.
        // builder.Services.Configure<ServiceDiscoveryOptions>(options =>
        // {
        //     options.AllowedSchemes = ["https"];
        // });

        return builder;
    }

    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();
            })
            .WithTracing(tracing =>
            {
                tracing.AddSource(builder.Environment.ApplicationName)
                    .AddAspNetCoreInstrumentation(tracing =>
                        // Exclude health check requests from tracing
                        tracing.Filter = context =>
                            !context.Request.Path.StartsWithSegments(HealthEndpointPath)
                            && !context.Request.Path.StartsWithSegments(AlivenessEndpointPath)
                    )
                    // Uncomment the following line to enable gRPC instrumentation (requires the OpenTelemetry.Instrumentation.GrpcNetClient package)
                    //.AddGrpcClientInstrumentation()
                    .AddHttpClientInstrumentation();
            });

        builder.AddOpenTelemetryExporters();

        return builder;
    }

    private static TBuilder AddOpenTelemetryExporters<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        // Standard OTLP exporter environment variables. Each signal goes to its own
        // OTEL_EXPORTER_OTLP_{TRACES,METRICS,LOGS}_ENDPOINT when set, and otherwise to
        // OTEL_EXPORTER_OTLP_ENDPOINT. Every endpoint is a complete URL, used as is.
        // Headers and protocol apply to all signals.
        var configuration = builder.Configuration;
        var baseEndpoint = configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        var headers = configuration["OTEL_EXPORTER_OTLP_HEADERS"];
        var protocol = ParseOtlpProtocol(configuration["OTEL_EXPORTER_OTLP_PROTOCOL"]);

        var tracesEndpoint = configuration["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"];
        var metricsEndpoint = configuration["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"];
        var logsEndpoint = configuration["OTEL_EXPORTER_OTLP_LOGS_ENDPOINT"];

        if (HasOtlpEndpoint(tracesEndpoint, baseEndpoint))
        {
            builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddOtlpExporter(options =>
                ConfigureOtlpExporter(options, tracesEndpoint, baseEndpoint, headers, protocol)));
        }

        if (HasOtlpEndpoint(metricsEndpoint, baseEndpoint))
        {
            builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddOtlpExporter(options =>
                ConfigureOtlpExporter(options, metricsEndpoint, baseEndpoint, headers, protocol)));
        }

        if (HasOtlpEndpoint(logsEndpoint, baseEndpoint))
        {
            builder.Logging.AddOpenTelemetry(logging => logging.AddOtlpExporter(options =>
                ConfigureOtlpExporter(options, logsEndpoint, baseEndpoint, headers, protocol)));
        }

        // Optional second trace destination (any OTLP/HTTP backend), in addition to the Aspire dashboard.
        var externalEndpoint = builder.Configuration["EXTERNAL_OTLP_ENDPOINT"];
        if (!string.IsNullOrWhiteSpace(externalEndpoint))
        {
            // When set in code, the endpoint must be the full traces URL.
            var tracesUrl = externalEndpoint.TrimEnd('/');
            if (!tracesUrl.EndsWith("/v1/traces", StringComparison.OrdinalIgnoreCase))
            {
                tracesUrl += "/v1/traces";
            }

            var options = new OtlpExporterOptions
            {
                Endpoint = new Uri(tracesUrl),
                Protocol = OtlpExportProtocol.HttpProtobuf,
                Headers = builder.Configuration["EXTERNAL_OTLP_HEADERS"],
            };

            builder.Services.AddOpenTelemetry().WithTracing(tracing =>
                tracing.AddProcessor(new BatchActivityExportProcessor(new OtlpTraceExporter(options))));
        }

        // Uncomment the following lines to enable the Azure Monitor exporter (requires the Azure.Monitor.OpenTelemetry.AspNetCore package)
        //if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
        //{
        //    builder.Services.AddOpenTelemetry()
        //       .UseAzureMonitor();
        //}

        return builder;
    }

    private static bool HasOtlpEndpoint(string? signalEndpoint, string? baseEndpoint) =>
        !string.IsNullOrWhiteSpace(signalEndpoint) || !string.IsNullOrWhiteSpace(baseEndpoint);

    private static void ConfigureOtlpExporter(
        OtlpExporterOptions options,
        string? signalEndpoint,
        string? baseEndpoint,
        string? headers,
        OtlpExportProtocol? protocol)
    {
        if (protocol is not null)
        {
            options.Protocol = protocol.Value;
        }

        // Endpoints are complete URLs and are used exactly as given: no signal path is appended.
        options.Endpoint = new Uri(!string.IsNullOrWhiteSpace(signalEndpoint) ? signalEndpoint : baseEndpoint!);

        if (!string.IsNullOrWhiteSpace(headers))
        {
            options.Headers = headers;
        }
    }

    // Null when unset, so the exporter keeps its default protocol.
    private static OtlpExportProtocol? ParseOtlpProtocol(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "grpc" => OtlpExportProtocol.Grpc,
            // "http" is not a value from the specification, but it is commonly used for OTLP/HTTP.
            "http/protobuf" or "http" => OtlpExportProtocol.HttpProtobuf,
            _ => throw new InvalidOperationException(
                $"Unsupported OTEL_EXPORTER_OTLP_PROTOCOL '{value}'. Use 'grpc' or 'http/protobuf'."),
        };

    public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddHealthChecks()
            // Add a default liveness check to ensure app is responsive
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // Adding health checks endpoints to applications in non-development environments has security implications.
        // See https://aka.ms/aspire/healthchecks for details before enabling these endpoints in non-development environments.
        if (app.Environment.IsDevelopment())
        {
            // All health checks must pass for app to be considered ready to accept traffic after starting
            app.MapHealthChecks(HealthEndpointPath);

            // Only health checks tagged with the "live" tag must pass for app to be considered alive
            app.MapHealthChecks(AlivenessEndpointPath, new HealthCheckOptions
            {
                Predicate = r => r.Tags.Contains("live")
            });
        }

        return app;
    }
}

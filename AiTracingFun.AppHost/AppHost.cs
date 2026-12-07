var builder = DistributedApplication.CreateBuilder(args);

// The phrase whose characters become span names. Override at start with
//   dotnet run --project AiTracingFun.AppHost -- --Parameters:phrase="Hello Traces"
var phrase = Param("phrase", "AI Observability is cool!");

// Azure OpenAI / Foundry (OpenAI v1-compatible endpoint).
var openAiEndpoint = Param("openai-endpoint", "https://foundry-gameday.openai.azure.com/openai/v1");
var openAiDeployment = Param("openai-deployment", "gpt-6.1-sol");

// Optional external OTLP backend for the poet's telemetry, read from the environment variables
// OTEL_EXPORTER_OTLP_ENDPOINT and OTEL_EXPORTER_OTLP_HEADERS of the shell that starts the AppHost.
var externalOtlpEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
var externalOtlpHeaders = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_HEADERS");

// Span name used for a space character. A literal space by default; set to e.g. "␠" if
// your backend renders blank span names badly.
var spaceSpanName = Param("space-span-name", " ");

// Plain (non-GenAI) spans between the model calls, with details about the poem and the
// process. Set to "false" for a pure staircase of letters.
var interludeSpans = Param("interlude-spans", "true");

var poet = builder.AddDotnetProject("poet", "../AiTracingFun.Web/AiTracingFun.Web.csproj")
    .WithExternalHttpEndpoints()
    .WithEnvironment("PHRASE", phrase)
    .WithEnvironment("OPENAI_ENDPOINT", openAiEndpoint)
    .WithEnvironment("OPENAI_DEPLOYMENT", openAiDeployment)
    .WithEnvironment("SPACE_SPAN_NAME", spaceSpanName)
    .WithEnvironment("INTERLUDE_SPANS", interludeSpans)
    .WithEnvironment("DASHBOARD_URL", (builder.Configuration["ASPNETCORE_URLS"] ?? "").Split(';')[0]);

// Only override when set: an empty value would replace the endpoint Aspire injects for its
// dashboard, and the poet would export no telemetry at all.
if (!string.IsNullOrWhiteSpace(externalOtlpEndpoint))
{
    poet.WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", externalOtlpEndpoint)
        .WithEnvironment("OTEL_EXPORTER_OTLP_HEADERS", externalOtlpHeaders ?? "");
}

// Optional settings: only wired up when a value is configured (user secrets, environment
// variables or command line), so the dashboard never prompts for them.
AddOptional("openai-key", "OPENAI_KEY", secret: true);                      // otherwise: Entra ID (az login)
// AddOptional("OTEL_EXPORTER_OTLP_ENDPOINT", "OTEL_EXPORTER_OTLP_ENDPOINT", secret: false); // e.g. https://otlp.nr-data.net
// AddOptional("OTEL_EXPORTER_OTLP_HEADERS", "OTEL_EXPORTER_OTLP_HEADERS", secret: true);    // e.g. Authorization=Api-Token dt0c01...

builder.Build().Run();

void AddOptional(string parameterName, string value, bool secret)
{
    if (!string.IsNullOrWhiteSpace(builder.Configuration[$"Parameters:{parameterName}"]))
    {
        poet.WithEnvironment(value, builder.AddParameter(parameterName, secret));
    }
}

// A parameter with a default that configuration (command line, environment, user secrets) can override.
IResourceBuilder<ParameterResource> Param(string name, string defaultValue) =>
    builder.AddParameter(name, builder.Configuration[$"Parameters:{name}"] is { Length: > 0 } value ? value : defaultValue);

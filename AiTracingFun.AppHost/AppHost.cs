var builder = DistributedApplication.CreateBuilder(args);

// The phrase whose characters become span names. Override at start with
//   dotnet run --project AiTracingFun.AppHost -- --Parameters:phrase="Hello Traces"
var phrase = Param("phrase", "AI Observability is cool!");

// Azure OpenAI / Foundry (OpenAI v1-compatible endpoint).
var openAiEndpoint = Param("openai-endpoint", "https://foundry-gameday.openai.azure.com/openai/v1");
var openAiDeployment = Param("openai-deployment", "gpt-6.1-sol");

// OTel (OpenTelemetry) configuration for exporting traces to an OTLP endpoint.
// The OTLP endpoint and headers can be configured via the "external-otlp-endpoint" and
// "external-otlp-headers" parameters, which are wired up to the environment variables
// OTEL_EXPORTER_OTLP_ENDPOINT and OTEL_EXPORTER_OTLP_HEADERS respectively.
var externalOtlpEndpoint = Param("external-otlp-endpoint", "https://otlp.nr-data.net");
var externalOtlpHeaders = Param("external-otlp-headers", "api-key=<YOUR_API_KEY>");

// Span name used for a space character. A literal space by default; set to e.g. "␠" if
// your backend renders blank span names badly.
var spaceSpanName = Param("space-span-name", " ");

var poet = builder.AddDotnetProject("poet", "../AiTracingFun.Web/AiTracingFun.Web.csproj")
    .WithExternalHttpEndpoints()
    .WithEnvironment("PHRASE", phrase)
    .WithEnvironment("OPENAI_ENDPOINT", openAiEndpoint)
    .WithEnvironment("OPENAI_DEPLOYMENT", openAiDeployment)
    .WithEnvironment("SPACE_SPAN_NAME", spaceSpanName)
    .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", externalOtlpEndpoint)
    .WithEnvironment("OTEL_EXPORTER_OTLP_HEADERS", externalOtlpHeaders)
    .WithEnvironment("DASHBOARD_URL", (builder.Configuration["ASPNETCORE_URLS"] ?? "").Split(';')[0]);

// Optional settings: only wired up when a value is configured (user secrets, environment
// variables or command line), so the dashboard never prompts for them.
AddOptional("openai-key", "OPENAI_KEY", secret: true);                        // otherwise: Entra ID (az login)
AddOptional("external-otlp-endpoint", "EXTERNAL_OTLP_ENDPOINT", secret: false); // e.g. https://<env>.live.dynatrace.com/api/v2/otlp
AddOptional("external-otlp-headers", "EXTERNAL_OTLP_HEADERS", secret: true);    // e.g. Authorization=Api-Token dt0c01...

builder.Build().Run();

void AddOptional(string parameterName, string environmentVariable, bool secret)
{
    if (!string.IsNullOrWhiteSpace(builder.Configuration[$"Parameters:{parameterName}"]))
    {
        poet.WithEnvironment(environmentVariable, builder.AddParameter(parameterName, secret));
    }
}

// A parameter with a default that configuration (command line, environment, user secrets) can override.
IResourceBuilder<ParameterResource> Param(string name, string defaultValue) =>
    builder.AddParameter(name, builder.Configuration[$"Parameters:{name}"] is { Length: > 0 } value ? value : defaultValue);

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Text.Json;
using AiTracingFun.Web;
using Azure.Identity;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenTelemetry.Instrumentation.Http;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var endpoint = new Uri(builder.Configuration["OPENAI_ENDPOINT"]
    ?? throw new InvalidOperationException("OPENAI_ENDPOINT is not set. Start the app through the AppHost."));
var deployment = builder.Configuration["OPENAI_DEPLOYMENT"]
    ?? throw new InvalidOperationException("OPENAI_DEPLOYMENT is not set. Start the app through the AppHost.");
var apiKey = builder.Configuration["OPENAI_KEY"];

builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource(AcrosticPoet.SourceName, AcrosticPoet.PlainSourceName));

// No child HTTP span under the letter spans: nothing but the characters belongs to the AI spans.
builder.Services.Configure<HttpClientTraceInstrumentationOptions>(options =>
    options.FilterHttpRequestMessage = request => request.RequestUri?.Host != endpoint.Host);

builder.Services.AddSingleton<IChatClient>(_ =>
{
    var clientOptions = new OpenAIClientOptions { Endpoint = endpoint };
#pragma warning disable OPENAI001 // token-based auth constructor is marked experimental
    var chatClient = string.IsNullOrWhiteSpace(apiKey)
        ? new ChatClient(deployment,
            new BearerTokenPolicy(new DefaultAzureCredential(), "https://cognitiveservices.azure.com/.default"),
            clientOptions)
        : new ChatClient(deployment, new ApiKeyCredential(apiKey), clientOptions);
#pragma warning restore OPENAI001

    return new ChatClientBuilder(chatClient.AsIChatClient())
        // Emits one span per call with the standard gen_ai.* attributes (model, token usage, messages).
        .UseOpenTelemetry(sourceName: AcrosticPoet.SourceName, configure: otel => otel.EnableSensitiveData = true)
        // Runs inside that span and renames it to the acrostic character.
        .Use(inner => new SpanRenamingChatClient(inner))
        .Build();
});
builder.Services.AddSingleton<AcrosticPoet>();

var app = builder.Build();
app.MapDefaultEndpoints();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/config", (AcrosticPoet poet) => new
{
    phrase = poet.DefaultPhrase,
    maxLength = AcrosticPoet.MaxPhraseLength,
    model = deployment,
});

// Streams the poem as newline-delimited JSON, one object per character of the phrase.
app.MapPost("/api/poem", async (PoemRequest request, AcrosticPoet poet, HttpContext http, IConfiguration config) =>
{
    var phrase = string.IsNullOrWhiteSpace(request.Phrase) ? poet.DefaultPhrase : request.Phrase.Trim();
    if (phrase.Length > AcrosticPoet.MaxPhraseLength)
    {
        return Results.BadRequest($"Phrase is limited to {AcrosticPoet.MaxPhraseLength} characters.");
    }

    http.Response.ContentType = "application/x-ndjson";
    var traceId = Activity.Current?.TraceId.ToString();
    var dashboard = config["DASHBOARD_URL"]?.TrimEnd('/');

    await WriteAsync(new
    {
        traceId,
        traceUrl = string.IsNullOrEmpty(dashboard) || traceId is null ? null : $"{dashboard}/traces/detail/{traceId}",
    });

    try
    {
        await poet.WriteAsync(phrase, line => WriteAsync(line), http.RequestAborted);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        app.Logger.LogError(ex, "Writing the poem failed");
        await WriteAsync(new { error = ex.Message });
    }

    return Results.Empty;

    async Task WriteAsync(object value)
    {
        await http.Response.WriteAsync(JsonSerializer.Serialize(value, JsonSerializerOptions.Web) + "\n");
        await http.Response.Body.FlushAsync();
    }
});

app.Run();

public sealed record PoemRequest(string? Phrase);

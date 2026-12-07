# AI tracing fun: the Acrostic Poet

A small .NET 11 / Aspire demo that hides a message in AI observability data.

You give it a phrase. An LLM writes an acrostic poem, one line per character, one model call per
line. Every model call is a normal GenAI span (`gen_ai.*` attributes, token usage, prompts) — except
that its **span name is the character**. Open the trace and the waterfall spells your phrase:

```
POST /api/poem
└─ invoke_agent acrostic-poet
   ├─ A  ██
   ├─ I    ██
   ├─    ██        <- the space
   ├─ O        ██
   ├─ b          ██
   …
   └─ !                      ██
```

## Run

```bash
dotnet run --project AiTracingFun.AppHost
```

Open the dashboard link from the console, then the `poet` endpoint. Type a phrase, press
**Write poem**, and follow the trace link.

### Choose the phrase at startup

```bash
dotnet run --project AiTracingFun.AppHost -- --Parameters:phrase="Hello Traces"
```

The web page is prefilled with it, and you can type a different one at any time (max 60 characters).

### Model access (Azure OpenAI / Foundry)

Defaults are in `AiTracingFun.AppHost/AppHost.cs`; override with `--Parameters:openai-endpoint=...`
and `--Parameters:openai-deployment=...`. The endpoint is the OpenAI v1-compatible one
(`https://<resource>.openai.azure.com/openai/v1`).

Authentication, either:

- **API key:** `dotnet user-secrets set "Parameters:openai-key" "<key>" --project AiTracingFun.AppHost`
- **Entra ID:** set no key and run `az login`; your account needs the *Cognitive Services OpenAI User* role.

### Send the traces to another backend too

Traces always go to the Aspire dashboard. To also send them to any OTLP/HTTP backend:

```bash
dotnet user-secrets set "Parameters:external-otlp-endpoint" "https://<your-backend>/otlp" --project AiTracingFun.AppHost
dotnet user-secrets set "Parameters:external-otlp-headers" "Authorization=Api-Token <token>" --project AiTracingFun.AppHost
```

`/v1/traces` is appended to the endpoint if missing. Only traces are sent there.

### Blank span name for spaces

A space becomes a span literally named `" "`. If your backend shows that badly, pick a visible
stand-in: `--Parameters:space-span-name="␠"`.

## How it works

| Where | What |
|---|---|
| `AiTracingFun.Web/AcrosticPoet.cs` | Walks the phrase; letters and digits get a model call, everything else a short "stanza break" span. Calls run in sequence, so sibling spans form a staircase in phrase order. |
| `SpanRenamingChatClient` (same file) | Sits inside the Microsoft.Extensions.AI OpenTelemetry chat client and renames the `chat <model>` span to the character. |
| `AiTracingFun.Web/Program.cs` | Chat client pipeline, the NDJSON streaming endpoint, and a filter that drops the HTTP client spans to the model endpoint so nothing clutters the staircase. |
| `AiTracingFun.ServiceDefaults/Extensions.cs` | Standard Aspire telemetry plus the optional second OTLP exporter. |

Each letter span also carries `acrostic.char`, `acrostic.index` and `acrostic.original_span_name`,
so you can still query the data properly — or sort by `acrostic.index` in backends that don't show
a waterfall.

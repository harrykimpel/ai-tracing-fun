# AI tracing fun: the Acrostic Poet

A small .NET 11 / Aspire demo that hides a message in AI observability data.

You give it a phrase. An LLM writes an acrostic poem, one line per character, one model call per
line. Every model call is a normal GenAI span (`gen_ai.*` attributes, token usage, prompts) — except
that its **span name is the character**.

Around every character sit ordinary, non-GenAI spans, so the full trace hides the phrase in plain
sight. Switch the view to AI spans only and it appears:

```
All spans                               AI spans only
POST /api/poem                          invoke_agent acrostic-poet
├─ invoke_agent acrostic-poet           A
├─ build prompt                         I
├─ A                                             <- the space
├─ validate line                        O
├─ count syllables                      b
├─ stream line to browser               …
├─ build prompt                         !
├─ I
├─ validate line
├─ review progress
├─ stream line to browser
├─                  <- the space
├─ stream line to browser
…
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

### Send the telemetry to another backend

By default the poet exports to the Aspire dashboard. To send its telemetry to your own OTLP
backend instead, set the standard OpenTelemetry environment variables in the shell that starts
the AppHost:

```bash
export OTEL_EXPORTER_OTLP_ENDPOINT="https://otlp.nr-data.net"
export OTEL_EXPORTER_OTLP_HEADERS="api-key=<YOUR_API_KEY>"
dotnet run --project AiTracingFun.AppHost
```

The AppHost reads both variables and passes them on to the poet. Things to know:

- They **replace** the dashboard's endpoint: traces, metrics and logs all go to your backend, and
  the trace link on the web page will not find the trace in the Aspire dashboard.
- Aspire sets `OTEL_EXPORTER_OTLP_PROTOCOL=grpc` for the poet, so the endpoint must accept
  OTLP/gRPC.
- Leave the variables unset and everything goes to the dashboard as before.

### AI spans and plain spans

**AI spans** carry `gen_ai.operation.name`, `gen_ai.provider.name` and `gen_ai.system`:

| Span | Operation |
|---|---|
| `invoke_agent acrostic-poet` | `invoke_agent`, spans the whole poem |
| a letter or digit | `chat`, the model call that writes the line (model, token usage, prompts) |
| a space or punctuation mark | `execute_tool`, the poet's `stanza_break` tool |

Every character of the phrase is an AI span, so a view filtered to AI spans (such as the trace
view in New Relic AI monitoring) shows the whole phrase, spaces and punctuation included.

**Plain spans** have no `gen_ai.*` attributes and nothing derived from the phrase. They also come
from a different instrumentation scope (`AiTracingFun.Workshop`; the AI spans use
`AiTracingFun.Poet`):

| Span name | When | Attributes |
|---|---|---|
| `build prompt` | before each model call | `prompt.messages`, `prompt.characters`, `prompt.context_lines` |
| `validate line` | after each model call | `poem.line.number`, `poem.line.starts_as_requested`, `poem.line.within_word_limit` |
| `count syllables` | after a model call, rotating | `poem.line.number`, `poem.line.characters`, `poem.line.words`, `poem.line.syllables`, `poem.line.longest_word` |
| `review progress` | after a model call, rotating | `poem.lines`, `poem.words`, `poem.unique_words`, `poem.elapsed_ms`, `poem.ms_per_line` |
| `check the workshop` | after a model call, rotating | `workshop.gc_heap_bytes`, `workshop.gen0_collections`, `workshop.thread_pool_threads`, `workshop.managed_thread_id`, `workshop.uptime_s` |
| `stream line to browser` | after every character | `stream.format`, `stream.line.characters`, `stream.lines_sent` |

All plain spans carry `acrostic.interlude = true`. For a pure staircase of letters, switch them
off: `--Parameters:interlude-spans=false`.

The tree is flat on purpose: every span, AI or plain, is a direct child of the `POST /api/poem`
request span, and the agent span is nobody's parent. No plain span is the descendant of an AI
span, and the full trace lists everything in time order.

### Blank span name for spaces

A space becomes a span literally named `" "`. If your backend shows that badly, pick a visible
stand-in: `--Parameters:space-span-name="␠"`.

## How it works

| Where | What |
|---|---|
| `AiTracingFun.Web/AcrosticPoet.cs` | Walks the phrase; letters and digits get a model call, everything else a "stanza break" tool span; plain spans surround each of them. Calls run in sequence, so the AI spans form a staircase in phrase order. |
| `SpanRenamingChatClient` (same file) | Sits inside the Microsoft.Extensions.AI OpenTelemetry chat client and renames the `chat <model>` span to the character. |
| `AiTracingFun.Web/Program.cs` | Chat client pipeline, the NDJSON streaming endpoint, and a filter that drops the HTTP client spans to the model endpoint, so the letter spans have no children. |
| `AiTracingFun.AppHost/AppHost.cs` | Parameters with defaults, and the pass-through of `OTEL_EXPORTER_OTLP_ENDPOINT` / `OTEL_EXPORTER_OTLP_HEADERS` to the poet. |
| `AiTracingFun.ServiceDefaults/Extensions.cs` | Standard Aspire telemetry setup (OTLP exporter for traces, metrics and logs). |

Each letter span also carries `acrostic.char`, `acrostic.index` and `acrostic.original_span_name`,
so you can still query the data properly — or sort by `acrostic.index` in backends that don't show
a waterfall.

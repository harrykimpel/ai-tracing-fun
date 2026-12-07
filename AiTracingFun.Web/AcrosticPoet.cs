using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;

namespace AiTracingFun.Web;

public sealed record PoemLine(int Index, string Char, string? Line);

/// <summary>
/// Writes an acrostic poem for a phrase: one LLM call per letter, strictly in sequence,
/// so the trace waterfall becomes a staircase of spans whose names spell the phrase.
/// </summary>
public sealed class AcrosticPoet(IChatClient chat, IConfiguration config)
{
    public const string SourceName = "AiTracingFun.Poet";
    public const string CharProperty = "acrostic.char";
    public const int MaxPhraseLength = 60;

    private static readonly ActivitySource Source = new(SourceName);

    private const string SystemPrompt = """
        You are a witty poet writing an acrostic poem about AI, observability and distributed tracing.
        You write one line at a time. Each reply is exactly one short line of verse (at most 8 words)
        that begins with the exact character you are asked for, and that continues the poem so far.
        Reply with the line only: no quotes, no numbering, no explanations.
        """;

    public string DefaultPhrase => config["PHRASE"] is { Length: > 0 } p ? p : "AI Observability is cool!";

    public async Task WriteAsync(string phrase, Func<PoemLine, Task> onLine, CancellationToken ct)
    {
        var spaceName = config["SPACE_SPAN_NAME"] is { Length: > 0 } s ? s : " ";
        var model = config["OPENAI_DEPLOYMENT"];

        using var agent = Source.StartActivity("invoke_agent acrostic-poet");
        agent?.SetTag("gen_ai.operation.name", "invoke_agent");
        agent?.SetTag("gen_ai.agent.name", "acrostic-poet");
        agent?.SetTag("gen_ai.request.model", model);
        agent?.SetTag("acrostic.phrase", phrase);

        var poem = new StringBuilder();
        var index = 0;

        // Enumerate text elements, not chars, so emoji and accented letters stay one span each.
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(phrase);
        while (elements.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            var ch = elements.GetTextElement();
            string? line = null;

            if (char.IsLetterOrDigit(ch, 0))
            {
                line = await WriteLineAsync(ch, index, poem.ToString(), ct);
                poem.AppendLine(line);
            }
            else
            {
                // Nothing to rhyme on: a short pause, traced as its own span.
                var name = string.IsNullOrWhiteSpace(ch) ? spaceName : ch;
                using var pause = Source.StartActivity(name);
                Tag(pause, ch, index, "stanza_break");
                await Task.Delay(150, ct);
                poem.AppendLine();
            }

            await onLine(new PoemLine(index, ch, line));
            index++;
        }
    }

    private async Task<string> WriteLineAsync(string ch, int index, string poemSoFar, CancellationToken ct)
    {
        var request = poemSoFar.Trim().Length == 0
            ? $"Start the poem. The first line must begin with the character '{ch}'."
            : $"The poem so far:\n{poemSoFar}\nWrite the next line. It must begin with the character '{ch}'.";

        // The span for this call is created by the OpenTelemetry chat client;
        // SpanRenamingChatClient picks up these properties and renames it to the character.
        var options = new ChatOptions
        {
            AdditionalProperties = new() { [CharProperty] = ch, ["acrostic.index"] = index },
        };

        var response = await chat.GetResponseAsync(
            [new(ChatRole.System, SystemPrompt), new(ChatRole.User, request)], options, ct);

        return response.Text.Trim();
    }

    internal static void Tag(Activity? activity, string ch, int index, string originalName)
    {
        if (activity is null || activity.GetTagItem("acrostic.original_span_name") is not null)
        {
            return;
        }

        activity.SetTag(CharProperty, ch);
        activity.SetTag("acrostic.index", index);
        activity.SetTag("acrostic.original_span_name", originalName);
    }
}

/// <summary>
/// Sits inside the OpenTelemetry chat client, so <see cref="Activity.Current"/> is the
/// GenAI "chat &lt;model&gt;" span. Renames that span to the acrostic character.
/// </summary>
public sealed class SpanRenamingChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Rename(options);
        try
        {
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }
        finally
        {
            Rename(options); // again, in case the name was touched while the call was in flight
        }
    }

    private static void Rename(ChatOptions? options)
    {
        if (Activity.Current is { Kind: ActivityKind.Client } span
            && span.Source.Name == AcrosticPoet.SourceName
            && options?.AdditionalProperties is { } props
            && props.TryGetValue(AcrosticPoet.CharProperty, out var value) && value is string ch)
        {
            var index = props.TryGetValue("acrostic.index", out var i) && i is int n ? n : -1;
            AcrosticPoet.Tag(span, ch, index, span.DisplayName);
            span.DisplayName = ch;
        }
    }
}

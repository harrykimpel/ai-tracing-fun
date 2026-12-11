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

    // How long a space/punctuation span lasts, and so how far the next letter starts after it.
    // SPACE_GAP_MS overrides it.
    public const int DefaultSpaceGapMs = 1200;

    // Stamped on every span that should count as an AI span. Backends key on one or the other:
    // gen_ai.provider.name is the current semantic convention, gen_ai.system its predecessor.
    internal const string Provider = "openai";

    // AI spans and plain spans come from different sources, so they also differ in
    // instrumentation scope and never share anything a backend could classify them by.
    public const string PlainSourceName = "AiTracingFun.Workshop";

    private static readonly ActivitySource Source = new(SourceName);
    private static readonly ActivitySource PlainSource = new(PlainSourceName);

    // Plain (non-GenAI) spans around every character. On by default; INTERLUDE_SPANS=false removes them.
    private readonly bool _plainSpans = PlainSpansEnabled(config);

    public static bool PlainSpansEnabled(IConfiguration config) =>
        !string.Equals(config["INTERLUDE_SPANS"], "false", StringComparison.OrdinalIgnoreCase);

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
        var spaceGap = int.TryParse(config["SPACE_GAP_MS"], out var gap) && gap >= 0 ? gap : DefaultSpaceGapMs;

        // The agent span covers the whole poem but is deliberately nobody's parent: every span
        // below is a direct child of the incoming request, AI and plain ones side by side. A plain
        // span is then never the descendant of an AI span, and the full trace lists all of them
        // in time order instead of grouping the letters under the agent.
        var request = Activity.Current;
        using var agent = Source.StartActivity("invoke_agent acrostic-poet");
        Activity.Current = request;
        agent?.SetTag("gen_ai.operation.name", "invoke_agent");
        agent?.SetTag("gen_ai.agent.name", "acrostic-poet");
        agent?.SetTag("gen_ai.request.model", model);
        MarkAsAi(agent);
        agent?.SetTag("acrostic.phrase", phrase);

        var poem = new StringBuilder();
        var started = Stopwatch.GetTimestamp();
        var linesWritten = 0;

        // Text elements, not chars, so emoji and accented letters stay one span each.
        var elements = new List<string>();
        var enumerator = System.Globalization.StringInfo.GetTextElementEnumerator(phrase);
        while (enumerator.MoveNext())
        {
            elements.Add(enumerator.GetTextElement());
        }

        for (var index = 0; index < elements.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var ch = elements[index];
            string? line = null;

            if (char.IsLetterOrDigit(ch, 0))
            {
                line = await WriteLineAsync(ch, index, poem.ToString(), ct);
                poem.AppendLine(line);
                linesWritten++;

                using (var check = Plain("validate line"))
                {
                    check?.SetTag("poem.line.number", linesWritten);
                    check?.SetTag("poem.line.starts_as_requested", line.StartsWith(ch, StringComparison.OrdinalIgnoreCase));
                    check?.SetTag("poem.line.within_word_limit", Words(line).Length <= 8);
                    if (check is not null)
                    {
                        await Task.Delay(20, ct);
                    }
                }

                // Between two model calls: a plain (non-GenAI) span about the poet's own work.
                if (_plainSpans && index < elements.Count - 1)
                {
                    await InterludeAsync(linesWritten, line, poem.ToString(), Stopwatch.GetElapsedTime(started), ct);
                }
            }
            else
            {
                // Nothing to rhyme on: the agent runs its "stanza_break" tool. A GenAI span like the
                // letters, so spaces and punctuation survive a view that only shows AI spans.
                var name = string.IsNullOrWhiteSpace(ch) ? spaceName : ch;

                using var pause = Source.StartActivity(name);
                pause?.SetTag("gen_ai.operation.name", "execute_tool");
                pause?.SetTag("gen_ai.tool.name", "stanza_break");
                pause?.SetTag("gen_ai.tool.type", "function");
                pause?.SetTag("gen_ai.request.model", model);
                MarkAsAi(pause);
                Tag(pause, ch, index, "execute_tool stanza_break");
                // Longer than a second: the next letter starts only after this span ends, and
                // backends that show start times to the second would otherwise print the same time.
                await Task.Delay(spaceGap, ct);
                poem.AppendLine();
            }

            using (var send = Plain("stream line to browser"))
            {
                send?.SetTag("stream.format", "ndjson");
                send?.SetTag("stream.line.characters", line?.Length ?? 0);
                send?.SetTag("stream.lines_sent", index + 1);
                await onLine(new PoemLine(index, ch, line));
            }
        }
    }

    /// <summary>Starts a plain span, or returns null when plain spans are switched off.</summary>
    private Activity? Plain(string name)
    {
        var span = _plainSpans ? PlainSource.StartActivity(name) : null;
        span?.SetTag("acrostic.interlude", true);
        return span;
    }

    internal static void MarkAsAi(Activity? activity)
    {
        if (activity?.GetTagItem("gen_ai.provider.name") is null)
        {
            activity?.SetTag("gen_ai.provider.name", Provider);
        }

        if (activity?.GetTagItem("gen_ai.system") is null)
        {
            activity?.SetTag("gen_ai.system", activity.GetTagItem("gen_ai.provider.name"));
        }
    }

    /// <summary>
    /// An ordinary internal span between two model calls. Its name and attributes describe the
    /// poet's workshop (the line just written, the poem so far, the process), never the phrase.
    /// </summary>
    private async Task InterludeAsync(int linesWritten, string line, string poem, TimeSpan elapsed, CancellationToken ct)
    {
        var step = (linesWritten - 1) % 3;
        using var span = Plain(step switch
        {
            0 => "count syllables",
            1 => "review progress",
            _ => "check the workshop",
        });

        switch (step)
        {
            case 0:
                var words = Words(line);
                span?.SetTag("poem.line.number", linesWritten);
                span?.SetTag("poem.line.characters", line.Length);
                span?.SetTag("poem.line.words", words.Length);
                span?.SetTag("poem.line.syllables", words.Sum(Syllables));
                span?.SetTag("poem.line.longest_word", words.MaxBy(w => w.Length) ?? "");
                break;
            case 1:
                var allWords = Words(poem);
                span?.SetTag("poem.lines", linesWritten);
                span?.SetTag("poem.words", allWords.Length);
                span?.SetTag("poem.unique_words", allWords.Distinct(StringComparer.OrdinalIgnoreCase).Count());
                span?.SetTag("poem.elapsed_ms", (long)elapsed.TotalMilliseconds);
                span?.SetTag("poem.ms_per_line", (long)(elapsed.TotalMilliseconds / linesWritten));
                break;
            default:
                span?.SetTag("workshop.gc_heap_bytes", GC.GetTotalMemory(forceFullCollection: false));
                span?.SetTag("workshop.gen0_collections", GC.CollectionCount(0));
                span?.SetTag("workshop.thread_pool_threads", ThreadPool.ThreadCount);
                span?.SetTag("workshop.managed_thread_id", Environment.CurrentManagedThreadId);
                span?.SetTag("workshop.uptime_s", (long)(DateTime.UtcNow - Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds);
                break;
        }

        await Task.Delay(60, ct); // long enough to be visible in the waterfall
    }

    private static string[] Words(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim().Trim('.', ',', ';', ':', '!', '?', '"', '\'', '(', ')', '-', '—'))
            .Where(w => w.Length > 0)
            .ToArray();

    // Rough estimate: one syllable per group of consecutive vowels.
    private static int Syllables(string word)
    {
        var count = 0;
        var inVowels = false;
        foreach (var c in word.ToLowerInvariant())
        {
            var vowel = "aeiouy".Contains(c);
            if (vowel && !inVowels)
            {
                count++;
            }

            inVowels = vowel;
        }

        return Math.Max(count, 1);
    }

    private async Task<string> WriteLineAsync(string ch, int index, string poemSoFar, CancellationToken ct)
    {
        string request;
        using (var prep = Plain("build prompt"))
        {
            request = poemSoFar.Trim().Length == 0
                ? $"Start the poem. The first line must begin with the character '{ch}'."
                : $"The poem so far:\n{poemSoFar}\nWrite the next line. It must begin with the character '{ch}'.";
            prep?.SetTag("prompt.messages", 2);
            prep?.SetTag("prompt.characters", SystemPrompt.Length + request.Length);
            prep?.SetTag("prompt.context_lines", poemSoFar.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            if (prep is not null)
            {
                await Task.Delay(25, ct);
            }
        }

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
            AcrosticPoet.MarkAsAi(span);
            span.DisplayName = ch;
        }
    }
}

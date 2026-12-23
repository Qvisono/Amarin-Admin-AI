using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;
using Entry = Amarin.Tools.EventLogPreview.Entry;

namespace Amarin.AdminAI.Benchmarks;

internal static partial class FastToolsLab
{
    private static void CompareDiagnostics(string run, int samples)
    {
        // Один и тот же необработанный текст проверяем через обе проекции. Это проверка лимитов,
        // а не разрешение применять группировку к произвольной программе или к исходному коду.
        var fixtures = Corpus().ToArray();
        using var facts = File.CreateText(Path.Combine(run, "facts.jsonl"));
        foreach (var fixture in fixtures)
        {
            var result = new ToolResult(!fixture.Failed, fixture.Input);
            foreach (var variant in new[] { "prefix", "diagnostic" })
            {
                var name = variant == "prefix" ? "" : "event_log";
                var agent = Agent.FormatToolResult(result, name);
                var chat = ChatToolPreview.FormatCallForApi(name, result);
                var missing = fixture.Required.Where(fact => !agent.Contains(fact, StringComparison.Ordinal) ||
                    !chat.Contains(fact, StringComparison.Ordinal)).ToArray();
                var status = !fixture.Failed || (agent.StartsWith("ERROR: ", StringComparison.Ordinal) &&
                    chat.StartsWith("ERROR: ", StringComparison.Ordinal));
                facts.WriteLine(JsonSerializer.Serialize(new { fixture.Id, variant, missing, status }));
                if (!status || variant == "diagnostic" && (missing.Length != 0 || agent.Length > 12000 || chat.Length > 12000))
                {
                    throw new InvalidDataException(fixture.Id);
                }
            }
        }

        var first = new Entry("2026-01-02 12:34:56", "Ошибка", 1001, "Service", "Ошибка запуска");
        var last = first with { Time = "2026-01-02 12:35:00", Id = 1002, Provider = "Driver", Message = "Нет доступа" };
        var batches = new Dictionary<string, Entry[]>
        {
            ["short"] = [first, last],
            ["events"] = [.. Enumerable.Repeat(first, 80), last],
            ["distinct"] = Enumerable.Range(1, 80).Select(id => first with { Id = id }).ToArray(),
            ["overflow"] = [.. Enumerable.Repeat(first with { Message = new string('z', 220) }, 90), last]
        };
        string[] pairNames = ["net", "compact"];
        var variants = batches.Keys.ToDictionary(key => key, _ => pairNames);
        File.WriteAllText(Path.Combine(run, "manifest.json"), JsonSerializer.Serialize(new { variants, batches }));
        using var rows = File.CreateText(Path.Combine(run, "observations.jsonl"));
        using var views = File.CreateText(Path.Combine(run, "views.jsonl"));
        foreach (var (scenario, entries) in batches)
        {
            var original = EventLogPreview.Format(entries, false, default);
            for (var pair = -3; pair < samples; pair++)
            {
                for (var index = 0; index < 2; index++)
                {
                    var compact = (pair + index) % 2 == 0;
                    var variant = compact ? "compact" : "net";
                    var start = Stopwatch.GetTimestamp();
                    var allocated = GC.GetAllocatedBytesForCurrentThread();
                    var result = EventLogPreview.Format(entries, compact, default);
                    var message = Agent.FormatToolResult(result, "event_log");
                    var allocation = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var chat = ChatToolPreview.FormatCallForApi("event_log", result);
                    var truncated = ChatToolPreview.IsCallTruncatedForApi("event_log", result);
                    if (pair == 0)
                    {
                        views.WriteLine(JsonSerializer.Serialize(new { scenario, variant, message, truncated }));
                    }
                    if (chat != message || message.Length > 12000 || result.Output != original.Output ||
                        truncated != (scenario == "overflow" && !compact))
                    {
                        throw new InvalidDataException(scenario);
                    }
                    var expanded = message.ReplaceLineEndings("\n");
                    if (compact && scenario is "events" or "overflow")
                    {
                        var count = entries.Length - 1;
                        var marker = $"[Repeated {count} times] ";
                        if (!expanded.StartsWith(marker, StringComparison.Ordinal))
                        {
                            throw new InvalidDataException("Missing count");
                        }
                        expanded = string.Concat(Enumerable.Repeat(entries[0].Header + "\n" +
                            entries[0].Message + "\n\n", count - 1)) + expanded[marker.Length..];
                    }
                    var exact = expanded == original.Output.ReplaceLineEndings("\n");
                    if (exact == truncated || entries.Any(e => !message.Contains(e.Header, StringComparison.Ordinal)))
                    {
                        throw new InvalidDataException("Changed event sequence");
                    }
                    rows.WriteLine(JsonSerializer.Serialize(new { scenario, pair, variant, ms, allocation,
                        bytes = Encoding.UTF8.GetByteCount(message), exact, truncated }));
                }
            }
        }
    }
}

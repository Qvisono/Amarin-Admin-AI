using System.Text;
using System.Text.Json;
using Amarin.Core;
using Amarin.Tools;
using Entry = Amarin.Tools.EventLogPreview.Entry;

namespace Amarin.AdminAI.Tests;

public sealed class DiagnosticPreviewTests
{
    private static Entry Sample => new("2026-01-02 12:34:56", "Ошибка", 1001, "Service", "Ошибка запуска");

    private static string CheckViews(ToolResult result, string tool, bool truncated)
    {
        var agent = Agent.FormatToolResult(result, tool);
        Assert.Equal(agent, ChatToolPreview.FormatCallForApi(tool, result));
        Assert.Equal(truncated, ChatToolPreview.IsCallTruncatedForApi(tool, result));
        Assert.True(agent.Length <= ChatToolPreview.ApiLimit);
        var prepared = ApiContextLimiter.Prepare(
            [new ChatMessage { Name = tool, Role = "tool", ToolCallId = "id", Content = ChatContent.Text(agent) }]);
        Assert.Equal("id", prepared[0].ToolCallId);
        Assert.Equal(agent, ChatContent.ReadText(prepared[0].Content));
        return agent;
    }

    [Fact]
    public void Adjacent_events_are_equal_only_if_all_displayed_fields_match()
    {
        var first = Sample;
        Entry[] rows = [.. Enumerable.Repeat(first, 65), first with { Id = 1002 },
            first with { Time = "2026-01-02 12:34:57" }, first with { Provider = "Driver" },
            first with { Level = "Warning" }, first with { Message = "Нет доступа" }, first];
        var original = EventLogPreview.Format(rows, false, default);
        var compact = EventLogPreview.Format(rows, true, default);
        var view = CheckViews(compact, "event_log", false);
        Assert.Equal(original.Output, compact.Output);
        Assert.Equal(original.Output, CheckViews(original, "event_log", false));
        Assert.Equal(ChatToolPreview.ForJournal(original), ChatToolPreview.ForJournal(compact));
        Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(compact));
        Assert.Equal(original.Output, ChatToolPreview.FormatCallForApi("read_file", compact));
        Assert.Equal(original.Output, ChatToolPreview.FormatCallForApi("init_agent", compact));
        Assert.Equal("redacted", Agent.FormatToolResult(compact with { Output = "redacted" }, "event_log"));
        Assert.StartsWith("ERROR: ", Agent.FormatToolResult(compact with { Success = false }, "event_log"));
        Assert.Equal(original.Output, Agent.FormatToolResult(compact with { ImageBase64 = "image" }, "event_log"));
        var expanded = view.Replace("[Repeated 65 times] ",
            string.Concat(Enumerable.Repeat(first.Header + "\n" + first.Message + "\n\n", 64)), StringComparison.Ordinal);
        Assert.Equal(original.Output.ReplaceLineEndings("\n"), expanded);
    }

    [Fact]
    public void Precision_and_original_whitespace_survive_equality_checks()
    {
        var first = Sample with { OriginalMessage = "a  b", Message = "a b", Timestamp = DateTime.UnixEpoch };
        var second = first with { Timestamp = DateTime.UnixEpoch.AddTicks(1) };
        var third = first with { OriginalMessage = "a b" };
        var rows = Enumerable.Range(0, 30).SelectMany(_ => new[] { first, second, third }).ToArray();
        var result = EventLogPreview.Format(rows, true, default);
        Assert.True(result.Output.Length > 4000);
        Assert.Equal(result.Output, CheckViews(result, "event_log", false));
        Assert.Null(result.Diagnostic);
    }

    [Fact]
    public void Long_repeated_events_fit_without_a_false_truncation_flag()
    {
        var rows = Enumerable.Repeat(Sample with { Message = new string('я', 280) }, 100).ToArray();
        var grouped = EventLogPreview.Format(rows, true, default);
        var normal = EventLogPreview.Format(rows, false, default);
        Assert.Equal(normal.Output, grouped.Output);
        Assert.StartsWith("[Repeated 100 times]", CheckViews(grouped, "event_log", false));
        Assert.Contains("middle omitted", CheckViews(normal, "event_log", true));
    }

    [Fact]
    public void Incomplete_or_short_batches_never_coalesce()
    {
        foreach (var rows in new[] { Enumerable.Repeat(Sample, 2), Enumerable.Repeat(Sample with { Incomplete = true }, 80) })
        {
            var result = EventLogPreview.Format(rows.ToArray(), true, default);
            Assert.Equal(result.Output, CheckViews(result, "event_log", rows.First().Incomplete));
        }
    }

    [Fact]
    public void Preserve_every_header_and_each_message_tail_when_unique_events_overflow()
    {
        var rows = Enumerable.Range(1, 100).Select(i => Sample with
        {
            Id = i, Message = $"begin-{i} " + new string('x', 240) + $" end-{i}!"
        }).ToArray();
        var result = EventLogPreview.Format(rows, true, default);
        var text = CheckViews(result, "event_log", true);
        Assert.Contains("middle omitted", text);
        foreach (var row in rows)
        {
            Assert.Contains(row.Header, text);
            Assert.Contains($"begin-{row.Id} ", text);
            Assert.Contains($" end-{row.Id}!", text);
        }
    }

    [Fact]
    public void Exit_and_both_streams_survive_early_and_late_limits()
    {
        var output = "begin stdout\n" + new string('A', 50_000) + "\nlast stdout";
        var error = "first error\n" + new string('B', 24_000) + "\nerror 8821 src/б.cs:37";
        var result = PowerShellHelper.BuildResult(17, output, error, 32_000, 16_000);
        Assert.False(result.Success);
        var view = CheckViews(result, "run_powershell", true);
        Assert.StartsWith("ERROR: Exit code: 17", view);
        Assert.Contains("--- stdout ---\nbegin stdout", view);
        Assert.Contains("last stdout\n--- stderr ---\nfirst error", view);
        Assert.EndsWith("error 8821 src/б.cs:37", view);
        Assert.DoesNotContain("last stdout", result.Output);
        Assert.DoesNotContain("last stdout", Agent.FormatToolResult(result, "other"));
        var shortResult = PowerShellHelper.BuildResult(0, "OK", "", 32_000, 16_000);
        Assert.Equal(shortResult.Output, CheckViews(shortResult, "run_powershell", false));
    }

    [Fact]
    public void Diagnostic_limits_preserve_utf16_boundaries_and_tail()
    {
        foreach (var limit in new[] { 4000, 12000, 16000, 24000, 32000, 48000 })
        {
            foreach (var n in new[] { limit - 1, limit, limit + 1 })
            {
                var value = new string('z', n - 4) + "TAIL";
                var view = CheckViews(ToolResult.Ok(value), "event_log", n > 12_000);
                Assert.EndsWith("TAIL", view);
            }
        }
        var utf8 = new UTF8Encoding(false, true);
        var unicode = string.Concat(Enumerable.Repeat("😀", 8000));
        for (var n = 290; n <= 310; n++)
        {
            var clipped = DiagnosticView.Ends(unicode, n);
            Assert.True(clipped.Length <= n);
            Assert.Equal(clipped, utf8.GetString(utf8.GetBytes(clipped)));
        }
    }

    [Fact]
    public async Task Parallel_batches_and_cancellation_have_no_shared_state()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => EventLogPreview.Format([Sample], true, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new EventLogTool().ExecuteAsync(
            ToolArguments.Parse("""{"action":"read"}"""), cts.Token));
        var tasks = Enumerable.Range(1, 2).Select(id => Task.Run(() =>
            EventLogPreview.Format(Enumerable.Repeat(Sample with { Id = id }, 80).ToArray(), true, default)));
        var views = await Task.WhenAll(tasks);
        Assert.Contains("ID 1 |", CheckViews(views[0], "event_log", false));
        Assert.DoesNotContain("ID 1 |", CheckViews(views[1], "event_log", false));
    }
}

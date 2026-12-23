using System.Text;

namespace Amarin.Tools;

/// <summary>Только для текущего результата. В историю передаётся готовый текст, без исходных потоков.</summary>
internal sealed record DiagnosticView(string Tool, string Source, bool Success, string Text, bool Truncated)
{
    internal const int Limit = 12_000;
    private const string Gap = "\n... [middle omitted] ...\n";

    internal static DiagnosticView? For(string name, ToolResult result) =>
        result.Diagnostic is { } view && name == view.Tool && result.Success == view.Success &&
        ReferenceEquals(result.Output, view.Source) && !result.HasImages && !result.HasFiles &&
        result.Instruction is null && result.Deferred is null ? view : null;

    // Маркер входит в бюджет. Не делим суррогатные пары и CRLF по границе.
    internal static string Ends(string value, int budget)
    {
        if (value.Length <= budget)
        {
            return value;
        }
        if (budget <= Gap.Length + 4)
        {
            return budget >= 3 ? "..." : "";
        }
        var left = (budget - Gap.Length) / 2;
        var right = value.Length - (budget - Gap.Length - left);
        if (char.IsLowSurrogate(value[left]) || value[left - 1] == '\r' && value[left] == '\n')
        {
            left--;
        }
        if (char.IsLowSurrogate(value[right]) || value[right - 1] == '\r' && value[right] == '\n')
        {
            right++;
        }
        return string.Concat(value.AsSpan(0, left), Gap, value.AsSpan(right));
    }

    internal static ToolResult Shell(ToolResult result, int exitCode, string stdout, string stderr,
        int maxStdout, int maxStderr)
    {
        var prefix = result.Success ? "" : "ERROR: ";
        if (result.Output.Length + prefix.Length <= Limit && stdout.Length <= maxStdout && stderr.Length <= maxStderr)
        {
            return result;
        }

        // Раздельный бюджет исключает ситуацию, когда длинный stdout вытеснил весь stderr.
        var header = $"{prefix}Exit code: {exitCode}";
        var outLabel = stdout.Length == 0 ? "" : "\n--- stdout ---\n";
        var errLabel = stderr.Length == 0 ? "" : "\n--- stderr ---\n";
        var space = Limit - header.Length - outLabel.Length - errLabel.Length;
        var err = Math.Min(stderr.Length, maxStderr);
        var output = Math.Min(Math.Min(stdout.Length, maxStdout), space - Math.Min(err, space / 2));
        err = Math.Min(err, space - output);
        var text = header + outLabel + Ends(stdout, output) + errLabel + Ends(stderr, err);
        return result with { Diagnostic = new("run_powershell", result.Output, result.Success, text, true) };
    }
}

/// <summary>Сравниваются только соседние записи до сборки текста. Данные не разбираются по разделителям.</summary>
internal static class EventLogPreview
{
    internal sealed record Entry(string Time, string Level, int Id, string Provider, string Message,
        bool Incomplete = false, DateTime? Timestamp = null, string? OriginalMessage = null)
    {
        internal string Header => $"[{Time}] {Level} | ID {Id} | {Provider}";
    }

    internal static ToolResult Format(IReadOnlyList<Entry> entries, bool compact, CancellationToken token)
    {
        var raw = new StringBuilder();
        var incomplete = false;
        var repeats = false;
        Entry? previous = null;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            raw.AppendLine(entry.Header);
            if (entry.Message.Length > 0)
            {
                raw.AppendLine(entry.Message);
            }
            raw.AppendLine();
            incomplete |= entry.Incomplete;
            if (compact && !repeats)
            {
                repeats = previous == entry;
                previous = entry;
            }
        }
        var source = raw.ToString().TrimEnd();
        var result = ToolResult.Ok(source);
        var group = repeats && !incomplete && source.Length >= 4_000;
        if (!group && source.Length <= DiagnosticView.Limit)
        {
            return incomplete ? result with { Diagnostic = new("event_log", source, true, source, true) } : result;
        }

        var lines = new List<(string Header, string Message)>(entries.Count);
        var remaining = DiagnosticView.Limit;
        for (var i = 0; i < entries.Count;)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[i];
            var end = i + 1;
            while (group && end < entries.Count && entry == entries[end])
            {
                end++;
            }
            var header = (end - i > 1 ? $"[Repeated {end - i} times] " : "") + entry.Header;
            lines.Add((header, entry.Message));
            remaining -= header.Length + 3;
            i = end;
        }

        var text = source;
        var truncated = incomplete;
        if (lines.Count < entries.Count || source.Length > DiagnosticView.Limit)
        {
            // Сначала резервируем все заголовки. Остаток делим между сообщениями,
            // возвращая неиспользованный бюджет коротких строк длинным.
            var sizes = lines.Select(line => line.Message.Length).Order().ToArray();
            var cap = 0;
            for (var i = 0; i < sizes.Length; i++)
            {
                cap = remaining / (sizes.Length - i);
                if (sizes[i] > cap)
                {
                    break;
                }
                remaining -= sizes[i];
            }
            if (remaining < 0 || cap < 40 && sizes.Length > 0 && sizes[^1] > cap)
            {
                text = DiagnosticView.Ends(source, DiagnosticView.Limit);
                truncated = true;
            }
            else
            {
                var view = new StringBuilder();
                foreach (var (header, message) in lines)
                {
                    token.ThrowIfCancellationRequested();
                    view.Append(header).Append('\n');
                    if (message.Length > 0)
                    {
                        view.Append(DiagnosticView.Ends(message, cap)).Append('\n');
                    }
                    view.Append('\n');
                    truncated |= message.Length > cap;
                }
                text = view.ToString().TrimEnd();
            }
        }
        if (text.Length >= source.Length && !incomplete && source.Length <= DiagnosticView.Limit)
        {
            return result;
        }
        return result with { Diagnostic = new("event_log", source, true, text, truncated) };
    }
}

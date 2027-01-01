using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Amarin.Core;

namespace Amarin.UI;

internal sealed partial class AssistantMessageView
{
    // У старых чатов и вложенных агентов идентификатор вызова бывает пустым.
    private readonly Dictionary<ToolRound, bool> _openGroups = [];
    private readonly HashSet<ToolCallRecord> _openResults = [];

    private static double StepFontSize => Math.Max(11.5, ChatFonts.BodySize * .85);

    /// <summary>Пояснение начинает группу, уточнение человека завершает её.</summary>
    internal static IEnumerable<List<ToolRound>> Groups(IReadOnlyList<ToolRound> rounds)
    {
        List<ToolRound> group = [];
        foreach (var round in rounds)
        {
            if (group.Count > 0 && (!string.IsNullOrWhiteSpace(round.ModelNote) ||
                !string.IsNullOrWhiteSpace(group[^1].FollowUpNote)))
            {
                yield return group;
                group = [];
            }
            group.Add(round);
        }
        if (group.Count > 0)
        {
            yield return group;
        }
    }

    private static bool Running(ToolCallRecord call) =>
        call.Status is ToolCallStatus.Pending or ToolCallStatus.Running ||
        call.NestedAgent?.Status == AgentRunStatus.Running;

    private sealed record StepState(List<ToolRound> Rounds, int CallCount, bool Active, int Failed, string FollowUp);

    private void UpdateTimeline(StackPanel panel, IReadOnlyList<ToolRound> rounds)
    {
        var index = 0;
        foreach (var group in Groups(rounds))
        {
            var first = group[0];
            var note = first.ModelNote;
            if (!string.IsNullOrWhiteSpace(note))
            {
                if (index >= panel.Children.Count || panel.Children[index] is not FrameworkElement { Tag: string old } || old != note)
                {
                    var prose = Note(note);
                    prose.Tag = note;
                    Put(prose);
                }
                else
                {
                    index++;
                }
            }

            var count = group.Sum(r => r.Calls.Count);
            var active = group.Any(r => r.Calls.Any(Running));
            var failed = group.Sum(r => r.Calls.Count(Failed));
            if (count == 0)
            {
                foreach (var round in group)
                {
                    if (!string.IsNullOrWhiteSpace(round.FollowUpNote)) { Put(BuildNoteRow(round.FollowUpNote)); }
                    if (ShowInfo(round)) { Put(BuildInfoRow(EngineLines.Display(round.InfoLine))); }
                }
                continue;
            }

            var step = index < panel.Children.Count ? panel.Children[index] as Expander : null;
            if (step?.Tag is StepState previous && previous.Rounds[0] == first)
            {
                // Уже завершённые группы оставляем на месте вместе с выделением и прокруткой.
                index++;
                if (!previous.Active && !active && group[^1] != rounds[^1] && previous.Rounds.Count == group.Count &&
                    previous.CallCount == count && previous.Failed == failed && previous.FollowUp == group[^1].FollowUpNote)
                {
                    continue;
                }
            }
            else
            {
                step = new Expander
                {
                    Style = (Style)Host.FindResource("StepExpander"),
                    IsExpanded = _openGroups.GetValueOrDefault(first)
                };
                step.Expanded += StepToggled;
                step.Collapsed += StepToggled;
                Put(step);
            }

            // Обновление статуса не меняет выбор человека и не запускает блик заново.
            if (step.Tag is not StepState oldState || oldState.CallCount != count ||
                oldState.Active != active || oldState.Failed != failed)
            {
                var header = StepHeader(count, active, failed);
                step.Header = header;
                AutomationProperties.SetName(step, failed > 0 ? InlineText(header) : header.Text);
            }
            step.Tag = new StepState(group, count, active, failed, group[^1].FollowUpNote);
            if (step.IsExpanded) { UpdateStepBody(step, group); }
            else if (!step.IsLoaded || !UiMotion.Enabled) { step.Content = null; }
        }

        // Предупреждения и кнопка разрешения домена доступны снаружи даже у вложенного
        // агента. Для них не нужно открывать все команды и результаты по пути к вызову.
        if (panel == ToolsHost) { Notices(rounds); }

        void Notices(IReadOnlyList<ToolRound> items)
        {
            foreach (var round in items)
            {
                if (round.GuardOutcome is SynGuardOutcome.Failed or SynGuardOutcome.Unparsed)
                {
                    Notice(round, () => BuildGuardOutcomeRow(round));
                }
                foreach (var call in round.Calls)
                {
                    if (call.NestedAgent is { } agent) { Notices(agent.ToolRounds); }
                    if (Failed(call))
                    {
                        Notice(call, () => BuildGuardBlockedNotice(call) ?? BuildBlockedDomainNotice(call));
                    }
                }
            }
        }

        void Notice(object source, Func<FrameworkElement?> create)
        {
            if (index < panel.Children.Count && panel.Children[index] is FrameworkElement row && row.Tag == source)
            {
                index++;
            }
            else if (create() is { } notice)
            {
                notice.Tag = source;
                Put(notice);
            }
        }

        if (index < panel.Children.Count)
        {
            panel.Children.RemoveRange(index, panel.Children.Count - index);
        }

        void Put(FrameworkElement element)
        {
            if (index < panel.Children.Count) { panel.Children.RemoveAt(index); }
            panel.Children.Insert(index++, element);
            if (panel.IsVisible && element.IsVisible)
            {
                UiMotion.Enter(element, dy: 5, milliseconds: 180);
            }
        }
    }

    private void StepToggled(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != sender || sender is not Expander { Tag: StepState state } step)
        {
            return;
        }
        _openGroups[state.Rounds[0]] = step.IsExpanded;
        if (step.IsExpanded)
        {
            UpdateStepBody(step, state.Rounds);
        }
    }

    private static bool ShowInfo(ToolRound round) => !string.IsNullOrWhiteSpace(round.InfoLine) &&
        round.InfoLine != EngineLines.RunningTools && !round.InfoLine.StartsWith(EngineLines.ToolsDone, StringComparison.Ordinal);

    private FrameworkElement Note(string text)
    {
        RichTextBox Prose()
        {
            var box = ChatMessageViews.CreateReadOnlyBox("Text.Body", ChatFonts.BodySize, ChatFonts.AssistantLine);
            ChatMarkdown.Write(box, Host, text, ChatFonts.BodySize, ChatFonts.AssistantLine);
            box.Margin = new Thickness(0, 3, 0, 0);
            return box;
        }

        if (text.Length <= 600 && text.Count(c => c == '\n') < 7)
        {
            return Prose();
        }

        var title = ThinkingNote.Shorten(text);
        var more = new Expander
        {
            Style = (Style)Host.FindResource("StepExpander"),
            Header = new TextBlock { Text = title, FontSize = StepFontSize, TextTrimming = TextTrimming.CharacterEllipsis }
        };
        AutomationProperties.SetName(more, title);
        more.Expanded += (_, _) => more.Content ??= Prose();
        return more;
    }

    private static string Target(ToolCallRecord call)
    {
        try
        {
            var args = ToolArguments.Parse(call.ArgumentsJson);
            if (args.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "command", "query", "pattern", "save_as", "path", "url", "action", "name", "group", "prompt" })
                {
                    if (args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
                        value.GetString() is { Length: > 0 } text)
                    {
                        return text.ReplaceLineEndings(" ");
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Старый вызов мог сохраниться до последней дельты. Его всё равно можно открыть.
        }

        return call.ArgumentsJson == "{}" ? "" : call.ArgumentsJson.ReplaceLineEndings(" ");
    }

    // Показываем заменённый фрагмент из вызова, не перечитывая файл с диска:
    // к моменту открытия старой переписки файл мог уже измениться.
    private static void AddLineCounts(ToolCallRecord call, TextBlock counts)
    {
        if (call.Name != "edit_file" || call.Status != ToolCallStatus.Done || !call.Success)
        {
            return;
        }

        JsonElement args;
        try
        {
            args = ToolArguments.Parse(call.ArgumentsJson);
        }
        catch (JsonException)
        {
            return;
        }

        // Для replace_all число замен неизвестно.
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("path", out var path) ||
            path.ValueKind != JsonValueKind.String ||
            args.TryGetProperty("replace_all", out var all) && all.ValueKind != JsonValueKind.False ||
            !args.TryGetProperty("old_string", out var before) || before.ValueKind != JsonValueKind.String ||
            !args.TryGetProperty("new_string", out var after) || after.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var oldLines = Lines(before.GetString()!);
        var newLines = Lines(after.GetString()!);
        var start = 0;
        while (start < Math.Min(oldLines.Length, newLines.Length) && oldLines[start] == newLines[start])
        {
            start++;
        }
        var end = 0;
        while (end < Math.Min(oldLines.Length, newLines.Length) - start && oldLines[^(end + 1)] == newLines[^(end + 1)])
        {
            end++;
        }
        var added = newLines.Length - start - end;
        var removed = oldLines.Length - start - end;
        void Count(string text, string brush)
        {
            var run = new Run("   " + text) { FontWeight = FontWeights.SemiBold };
            run.SetResourceReference(TextElement.ForegroundProperty, brush);
            counts.Inlines.Add(run);
        }
        if (added > 0) { Count("+" + added, "Status.Success"); }
        if (removed > 0) { Count("-" + removed, "Status.Danger"); }
        static string[] Lines(string text)
        {
            var normalized = text.ReplaceLineEndings("\n");
            if (normalized.EndsWith('\n')) { normalized = normalized[..^1]; }
            return text.Length == 0 ? [] : normalized.Split('\n');
        }
    }

    private static string ToolCount(int count)
    {
        var form = count == 1 ? "One" : count % 100 is >= 11 and <= 14 ? "Many" :
            (count % 10) switch { 1 => "Other", 2 or 3 or 4 => "Few", _ => "Many" };
        return Loc.Format($"S.Step.Tools.{form}", count);
    }

    private static TextBlock StepHeader(int count, bool active, int failed)
    {
        var header = new TextBlock
        {
            Text = ToolCount(count), FontSize = StepFontSize,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        header.SetResourceReference(TextBlock.ForegroundProperty, active ? "Text.Tertiary" : "Text.Muted");
        if (active) { StepReveal.Shimmer(header); }
        if (failed > 0)
        {
            var status = new Run("   ·   " + Loc.Get("S.Journal.StatusFailed") + (failed > 1 ? $" ×{failed}" : ""));
            status.SetResourceReference(TextElement.ForegroundProperty, "Status.Danger");
            header.Inlines.Add(status);
        }
        return header;
    }

    private void UpdateStepBody(Expander step, List<ToolRound> group)
    {
        var body = (StackPanel)(step.Content ??= new StackPanel());
        var index = 0;
        void Put(UIElement child)
        {
            if (index < body.Children.Count) { body.Children.RemoveAt(index); }
            body.Children.Insert(index++, child);
        }

        foreach (var round in group)
        {
            if (round.Reasoning is { } reasoning)
            {
                // Смена статуса соседней команды не должна сбрасывать выделение и прокрутку.
                if (index < body.Children.Count && body.Children[index] is Expander fold && fold.Tag == reasoning)
                {
                    index++;
                }
                else
                {
                    Put(ReasoningFold(reasoning, round.ThinkingDuration));
                }
            }
            else if (round.ThinkingDuration.TotalSeconds >= .5)
            {
                var thought = ThoughtLabel(round.ThinkingDuration, false);
                thought.Margin = new Thickness(22, 4, 0, 4);
                Put(thought);
            }
            foreach (var call in round.Calls)
            {
                if (index < body.Children.Count && body.Children[index] is Expander row && row.Tag == call)
                {
                    UpdateCall(row, call);
                    index++;
                }
                else
                {
                    Put(BuildCallRow(call));
                }
                if (call.NestedAgent is { } agent)
                {
                    if (index < body.Children.Count && body.Children[index] is Expander nested && nested.Tag == agent)
                    {
                        UpdateNestedAgent(nested, agent);
                        index++;
                    }
                    else
                    {
                        Put(BuildNestedAgentExpander(call));
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(round.FollowUpNote))
            {
                Put(BuildNoteRow(round.FollowUpNote));
            }
            if (ShowInfo(round))
            {
                Put(BuildInfoRow(EngineLines.Display(round.InfoLine)));
            }
        }
        if (index < body.Children.Count) { body.Children.RemoveRange(index, body.Children.Count - index); }
    }

    private static bool Failed(ToolCallRecord call) =>
        call.Status == ToolCallStatus.Failed || (call.Status == ToolCallStatus.Done && !call.Success);

    // До первой раскладки TextBlock.Text ещё не содержит добавленные через Inlines фрагменты.
    private static string InlineText(TextBlock block) => string.Concat(block.Inlines.OfType<Run>().Select(run => run.Text));

    private Expander BuildCallRow(ToolCallRecord call)
    {
        var row = new Expander { Tag = call, Style = (Style)Host.FindResource("ToolCallExpander") };
        UpdateCall(row, call);
        row.Expanded += (_, e) =>
        {
            if (e.OriginalSource != row) { return; }
            _openResults.Add(call);
            row.Content ??= CallDetails(call);
        };
        row.Collapsed += (_, e) =>
        {
            if (e.OriginalSource == row) { _openResults.Remove(call); }
        };
        row.IsExpanded = _openResults.Contains(call);
        return row;
    }

    // Запись вызова меняется на месте. Снимок позволяет оставить открытый вывод
    // с выделением и прокруткой, когда обновление пришло от соседнего вызова.
    private sealed record CallState(string Name, string Arguments, ToolCallStatus Status, bool Success,
        TimeSpan Duration, string Cost, bool Truncated, string Result, string? AgentModel);

    private void UpdateCall(Expander row, ToolCallRecord call)
    {
        var state = new CallState(call.Name, call.ArgumentsJson, call.Status, call.Success, call.Duration,
            ChatFormat.Cost(call.Cost), call.TruncatedForModel, Result(call), call.NestedAgent?.ModelId);
        var previous = (row.Header as DockPanel)?.Tag as CallState;
        if (previous == state) { return; }

        var line = new DockPanel { Tag = state };
        var meta = new TextBlock
        {
            FontSize = StepFontSize, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "Text.Muted");
        if (call.Status is ToolCallStatus.Pending or ToolCallStatus.Running)
        {
            meta.Text = Loc.Get(call.Status == ToolCallStatus.Pending ? "S.Step.Pending" : "S.Journal.StatusRunning");
        }
        else
        {
            if (Failed(call) || call.TruncatedForModel)
            {
                var status = new Run(Failed(call) ? Loc.Get("S.Journal.StatusFailed") : "✂");
                status.SetResourceReference(TextElement.ForegroundProperty, Failed(call) ? "Status.Danger" : "Status.Warning");
                meta.Inlines.Add(status);
            }
            AddLineCounts(call, meta);
            var duration = call.Duration.TotalSeconds >= .5 ? ChatFormat.Duration(call.Duration) : "";
            foreach (var value in new[] { duration, state.Cost })
            {
                if (value.Length == 0) { continue; }
                meta.Inlines.Add(new Run((meta.Inlines.Count > 0 ? "  ·  " : "") + value));
            }
        }
        DockPanel.SetDock(meta, Dock.Right);
        line.Children.Add(meta);

        // Логотип появляется только после выбора модели агентом.
        if (ToolCatalog.IsAgentCall(call.Name)) { line.Children.Add(BuildAgentGlyph(state.AgentModel, 14)); }

        var target = Target(call);
        var preview = new TextBlock
        {
            FontSize = Math.Max(12, ChatFonts.BodySize * .9), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var name = new Run(call.Name) { FontFamily = ChatFonts.Mono };
        name.SetResourceReference(TextElement.ForegroundProperty, "Text.Tertiary");
        preview.Inlines.Add(name);
        if (target.Length > 0)
        {
            var value = new Run("   " + target);
            if (call.Name == "run_powershell") { value.FontFamily = ChatFonts.Mono; }
            value.SetResourceReference(TextElement.ForegroundProperty, "Text.Muted");
            preview.Inlines.Add(value);
        }
        line.Children.Add(preview);
        row.Header = line;
        AutomationProperties.SetName(row, (InlineText(preview) + " " + InlineText(meta)).TrimEnd());
        if (previous is null || previous.Arguments != state.Arguments || previous.Result != state.Result ||
            previous.Truncated != state.Truncated || Finished(previous.Status) != Finished(state.Status))
        {
            row.Content = row.IsExpanded ? CallDetails(call) : null;
        }
    }

    private static bool Finished(ToolCallStatus status) => status is ToolCallStatus.Done or ToolCallStatus.Failed;

    private static string Result(ToolCallRecord call) =>
        call.ResultText.Length > 0 ? call.ResultText : call.ResultPreview;

    private Border CallDetails(ToolCallRecord call)
    {
        var panel = new StackPanel();
        var frame = new Border
        {
            CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 2, 8, 3), Child = panel
        };
        frame.SetResourceReference(Border.BackgroundProperty, "Bg.Glass");
        AddText(Loc.Get("S.Journal.Arguments"), call.ArgumentsJson, 5);
        if (Finished(call.Status))
        {
            if (call.TruncatedForModel)
            {
                var note = new TextBlock
                {
                    Text = Loc.Get("S.Tools.TruncatedForModel"), FontSize = StepFontSize,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4)
                };
                note.SetResourceReference(TextBlock.ForegroundProperty, "Status.Warning");
                panel.Children.Add(note);
            }
            if (Result(call) is { Length: > 0 } result)
            {
                AddText(Loc.Get("S.Journal.Result"), result, 10);
            }
            else
            {
                var missing = new TextBlock
                {
                    Text = Loc.Get("S.Journal.NoResult"), FontSize = StepFontSize,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 6)
                };
                missing.SetResourceReference(TextBlock.ForegroundProperty, "Text.Muted");
                panel.Children.Add(missing);
            }
        }
        return frame;

        void AddText(string title, string text, int lines)
        {
            var header = new DockPanel();
            var label = new TextBlock { Text = title, FontSize = StepFontSize, VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Text.Muted");
            if (text.Length > 0)
            {
                var copy = CodeBlockView.CopyButton(Host, label, text);
                AutomationProperties.SetName(copy, Loc.Get("S.Common.Copy") + " " + title);
                DockPanel.SetDock(copy, Dock.Right);
                header.Children.Add(copy);
            }
            header.Children.Add(label);
            panel.Children.Add(header);
            var box = new TextBox
            {
                Text = text, IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap,
                MaxHeight = lines * ChatFonts.CodeLine, FontFamily = ChatFonts.Mono, FontSize = Math.Max(12, ChatFonts.CodeSize),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
                Margin = new Thickness(-2, 0, 0, 6)
            };
            AutomationProperties.SetName(box, title);
            box.SetResourceReference(Control.ForegroundProperty, "Text.Secondary");
            panel.Children.Add(box);
        }
    }
}

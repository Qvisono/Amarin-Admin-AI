using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using Amarin.Core;
using Amarin.Tools;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// Части сообщения, которых почти никогда не видно, строятся по требованию: список вызовов
/// инструментов — по разворачиванию, разбивка счёта — по наведению.
/// </summary>
/// <remarks>
/// Для ответа с десятком вызовов это сотни объектов на сообщение, и платила за них каждая
/// перерисовка ленты — то есть каждое открытие чата и каждое изменение состояния вызова.
/// </remarks>
[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class LazyMessagePartsTests
{
    private readonly WpfFixture _wpf;

    public LazyMessagePartsTests(WpfFixture wpf) => _wpf = wpf;

    private static MainWindow Window() =>
        Application.Current.Windows.OfType<MainWindow>().Single();

    private static ChatDisplayMessage WithTools() => new()
    {
        Role = "assistant",
        Id = "a1",
        Text = "готово",
        ResolvedModelId = "grok-4-6",
        ToolRounds =
        [
            new ToolRound
            {
                Calls =
                [
                    new ToolCallRecord
                    {
                        Id = "c1",
                        Name = "registry",
                        ArgumentsJson = "{}",
                        Status = ToolCallStatus.Done,
                        Success = true
                    }
                ]
            }
        ]
    };

    [Fact]
    public void Adjacent_calls_share_a_section_and_a_note_starts_the_next_section()
    {
        _wpf.Ui.Invoke(() =>
        {
            var message = WithTools();
            message.ToolRounds.Add(new ToolRound { Calls = [new ToolCallRecord
            {
                Name = "read_file", Status = ToolCallStatus.Done, Success = true
            }] });
            var last = new ToolCallRecord { Name = "run_powershell", Status = ToolCallStatus.Running };
            message.ToolRounds.Add(new ToolRound { ModelNote = "Проверю сборку.", Calls = [last] });
            var view = ChatMessageViews.CreateAssistant(Window(), message);
            Assert.Equal(3, view.ToolsHost.Children.Count);
            var first = Assert.IsType<Expander>(view.ToolsHost.Children[0]);
            Assert.False(first.IsExpanded);
            first.IsExpanded = true;
            Assert.Equal(2, Assert.IsType<StackPanel>(first.Content).Children.Count);
            Assert.IsType<RichTextBox>(view.ToolsHost.Children[1]);
            var running = Assert.IsType<Expander>(view.ToolsHost.Children[2]);
            Assert.False(running.IsExpanded);
            Assert.Null(running.Content);
            last.Status = ToolCallStatus.Done;
            last.Success = true;
            view.UpdateTools(message);
            Assert.Same(first, view.ToolsHost.Children[0]);
            Assert.True(first.IsExpanded);
            Assert.False(Assert.IsType<Expander>(view.ToolsHost.Children[2]).IsExpanded);
            return true;
        });
    }

    [Fact]
    public void A_file_change_has_one_row_that_toggles_the_exact_call_and_result()
    {
        _wpf.Ui.Invoke(() =>
        {
            var message = WithTools();
            var call = new ToolCallRecord
            {
                Name = "edit_file", Status = ToolCallStatus.Done, Success = true,
                ArgumentsJson = """{"path":"sample.cs","old_string":"a","new_string":"b"}""",
                ResultPreview = "sample.cs", ResultText = "Изменение сохранено"
            };
            message.ToolRounds[0].Calls[0] = call;
            var view = ChatMessageViews.CreateAssistant(Window(), message);
            var step = Assert.IsType<Expander>(view.ToolsHost.Children[0]);
            step.IsExpanded = true;
            var body = Assert.IsType<StackPanel>(step.Content);
            var row = Assert.IsType<Expander>(Assert.Single(body.Children.Cast<UIElement>()));
            Assert.StartsWith("edit_file", AutomationProperties.GetName(row), StringComparison.Ordinal);
            Assert.Contains("+1", AutomationProperties.GetName(row), StringComparison.Ordinal);
            Assert.Contains("-1", AutomationProperties.GetName(row), StringComparison.Ordinal);
            Assert.Null(row.Content);
            row.IsExpanded = true;
            Assert.Equal([call.ArgumentsJson, call.ResultText], DetailFields(row).Select(box => box.Text));
            row.IsExpanded = false;
            Assert.True(step.IsExpanded);
            return true;
        });
    }

    [Fact]
    public void The_tool_list_is_empty_until_it_is_opened()
    {
        _wpf.Ui.Invoke<object?>(() =>
        {
            var view = ChatMessageViews.CreateAssistant(Window(), WithTools());
            var expander = (Expander)view.ToolsHost.Children[0];

            Assert.False(expander.IsExpanded);
            Assert.Null(expander.Content);

            expander.IsExpanded = true;
            var body = Assert.IsType<StackPanel>(expander.Content);
            Assert.Single(body.Children.OfType<Expander>(), row => row.Tag is ToolCallRecord);
            return null;
        });
    }

    private static TextBox[] DetailFields(Expander row) =>
        Assert.IsType<StackPanel>(Assert.IsType<Border>(row.Content).Child).Children.OfType<TextBox>().ToArray();

    [Theory]
    [InlineData("search_web")]
    [InlineData("read_file")]
    [InlineData("write_file")]
    [InlineData("run_powershell")]
    [InlineData("init_agent")]
    [InlineData("mcp__demo__listFiles")]
    public void The_same_row_shows_the_literal_tool_name_from_queue_to_result(string name)
    {
        _wpf.Ui.Invoke(() =>
        {
            var message = WithTools();
            var round = message.ToolRounds[0];
            round.ThinkingDuration = TimeSpan.FromMilliseconds(50);
            var call = round.Calls[0];
            call.Name = name;
            call.Status = ToolCallStatus.Pending;
            call.Success = false;
            call.ArgumentsJson = """{"path":"sample.cs"}""";
            var view = ChatMessageViews.CreateAssistant(Window(), message);
            var group = Assert.IsType<Expander>(view.ToolsHost.Children[0]);
            group.IsExpanded = true;
            var body = Assert.IsType<StackPanel>(group.Content);
            var row = Assert.IsType<Expander>(Assert.Single(body.Children.Cast<UIElement>()));
            Assert.Null(row.Content);
            row.IsExpanded = true;
            foreach (var status in new[] { ToolCallStatus.Pending, ToolCallStatus.Running, ToolCallStatus.Done })
            {
                call.Status = status;
                if (status == ToolCallStatus.Done)
                {
                    call.Success = true;
                    call.ResultPreview = "готово";
                }
                view.UpdateTools(message);
                Assert.Same(row, Assert.Single(body.Children.Cast<UIElement>()));
                Assert.True(row.IsExpanded);
                var header = Assert.IsType<DockPanel>(row.Header);
                var preview = Assert.IsType<TextBlock>(header.Children[^1]);
                Assert.Equal(name, Assert.IsType<Run>(preview.Inlines.FirstInline).Text);
                Assert.StartsWith(name, AutomationProperties.GetName(row), StringComparison.Ordinal);
                Assert.Equal(status == ToolCallStatus.Done ? 2 : 1, DetailFields(row).Length);
            }
            Assert.Equal(call.ResultPreview, DetailFields(row)[1].Text);
            return true;
        });
    }

    [Fact]
    public void Updating_a_neighbor_preserves_the_open_result_and_selection()
    {
        _wpf.Ui.Invoke(() =>
        {
            var message = WithTools();
            var calls = message.ToolRounds[0].Calls;
            calls[0].ResultText = "first result";
            var neighbor = new ToolCallRecord { Name = "read_file", Status = ToolCallStatus.Running };
            calls.Add(neighbor);
            var view = ChatMessageViews.CreateAssistant(Window(), message);
            var group = Assert.IsType<Expander>(view.ToolsHost.Children[0]);
            group.IsExpanded = true;
            var body = Assert.IsType<StackPanel>(group.Content);
            var row = Assert.IsType<Expander>(body.Children[0]);
            row.IsExpanded = true;
            var output = DetailFields(row)[1];
            output.Select(0, 5);
            neighbor.Status = ToolCallStatus.Failed;
            view.UpdateTools(message);
            Assert.Same(row, body.Children[0]);
            Assert.Same(output, DetailFields(row)[1]);
            Assert.Equal("first", output.SelectedText);
            Assert.Contains(Loc.Get("S.Journal.StatusFailed"), AutomationProperties.GetName(group), StringComparison.Ordinal);
            return true;
        });
    }

    [Theory]
    [InlineData(320)]
    [InlineData(980)]
    public void Long_queries_fit_one_bounded_row_and_keep_the_cost_visible(int width)
    {
        _wpf.Ui.Invoke(() =>
        {
            var message = WithTools();
            var call = message.ToolRounds[0].Calls[0];
            call.Name = "search_web";
            call.ArgumentsJson = "{\"query\":\"" + new string('a', 500) + "\"}";
            call.Duration = TimeSpan.FromSeconds(4);
            call.Cost = new VeniceCost { HasData = true, Usd = .0054m };
            var view = ChatMessageViews.CreateAssistant(Window(), message);
            var group = Assert.IsType<Expander>(view.ToolsHost.Children[0]);
            group.IsExpanded = true;
            var row = Assert.IsType<Expander>(Assert.IsType<StackPanel>(group.Content).Children[0]);
            view.Root.Measure(new Size(width, double.PositiveInfinity));
            view.Root.Arrange(new Rect(0, 0, width, view.Root.DesiredSize.Height));
            view.Root.UpdateLayout();
            var toggle = Assert.IsType<ToggleButton>(row.Template.FindName("HeaderSite", row));
            Assert.Null(toggle.ToolTip);
            Assert.Equal(AutomationProperties.GetName(row), AutomationProperties.GetName(toggle));
            Assert.Equal(row.ActualWidth, toggle.ActualWidth, 1);
            Assert.InRange(toggle.ActualWidth, 200, Math.Min(width, 640));
            Assert.InRange(toggle.ActualHeight, 28, 34);
            var header = Assert.IsType<DockPanel>(row.Header);
            var meta = Assert.IsType<TextBlock>(header.Children[0]);
            Assert.True(meta.ActualWidth > 40);
            Assert.True(meta.TranslatePoint(new Point(meta.ActualWidth, 0), toggle).X <= toggle.ActualWidth);
            var preview = Assert.IsType<TextBlock>(header.Children[^1]);
            Assert.Equal(TextTrimming.CharacterEllipsis, preview.TextTrimming);
            Assert.True(preview.ActualWidth > 100 && preview.ActualWidth < width);
            Assert.All(preview.Inlines, run => Assert.Equal(FontWeights.Normal, run.FontWeight));
            Assert.Contains("$0,0054", AutomationProperties.GetName(row), StringComparison.Ordinal);
            toggle.IsChecked = true;
            Assert.True(row.IsExpanded);
            Assert.Equal(call.ArgumentsJson, DetailFields(row)[0].Text);
            return true;
        });
    }

    [Fact]
    public void A_short_call_keeps_its_width_when_the_chat_or_its_output_is_wider()
    {
        _wpf.Ui.Invoke(() =>
        {
            var message = WithTools();
            var call = message.ToolRounds[0].Calls[0];
            call.Name = "search_web";
            call.ArgumentsJson = """{"query":"WPF"}""";
            call.Duration = TimeSpan.FromSeconds(3);
            call.Cost = new VeniceCost { HasData = true, Usd = .0054m };
            call.ResultText = string.Concat(Enumerable.Repeat("Long result text. ", 50));
            var view = ChatMessageViews.CreateAssistant(Window(), message);
            var group = Assert.IsType<Expander>(view.ToolsHost.Children[0]);
            group.IsExpanded = true;
            var row = Assert.IsType<Expander>(Assert.IsType<StackPanel>(group.Content).Children[0]);
            void Layout(double width)
            {
                view.Root.Measure(new Size(width, double.PositiveInfinity));
                view.Root.Arrange(new Rect(0, 0, width, view.Root.DesiredSize.Height));
                view.Root.UpdateLayout();
            }

            Layout(560);
            var toggle = Assert.IsType<ToggleButton>(row.Template.FindName("HeaderSite", row));
            var compact = toggle.ActualWidth;
            Assert.InRange(compact, 100, 350);
            Layout(1400);
            Assert.Equal(compact, toggle.ActualWidth, 1);
            Assert.Equal(compact, row.ActualWidth, 1);
            row.IsExpanded = true;
            Layout(1400);
            Assert.Equal(compact, toggle.ActualWidth, 1);
            Assert.InRange(row.ActualWidth, compact + 1, 640);
            Assert.Equal(call.ResultText, DetailFields(row)[1].Text);
            row.IsExpanded = false;
            Layout(1400);
            Assert.Equal(compact, row.ActualWidth, 1);
            return true;
        });
    }

    [Fact]
    public void A_blocked_call_has_a_visible_warning_without_opening_the_list()
    {
        // Остановленный защитником вызов человек обязан увидеть, не разворачивая ничего руками.
        _wpf.Ui.Invoke<object?>(() =>
        {
            var message = WithTools();
            message.ToolRounds[0].Calls[0].Status = ToolCallStatus.Failed;
            message.ToolRounds[0].Calls[0].Success = false;
            message.ToolRounds[0].Calls[0].ResultPreview = SynGuard.BlockedMarker + " незачем";

            var view = ChatMessageViews.CreateAssistant(Window(), message);
            var expander = (Expander)view.ToolsHost.Children[0];

            Assert.False(expander.IsExpanded);
            Assert.Null(expander.Content);
            var notice = Assert.IsType<Border>(view.ToolsHost.Children[1]);
            Assert.Same(message.ToolRounds[0].Calls[0], notice.Tag);
            view.UpdateTools(message);
            Assert.Same(notice, view.ToolsHost.Children[1]);
            return null;
        });
    }

    [Theory]
    [InlineData(1, "1 инструмент")]
    [InlineData(2, "2 инструмента")]
    [InlineData(11, "11 инструментов")]
    [InlineData(21, "21 инструмент")]
    [InlineData(24, "24 инструмента")]
    public void Active_mixed_calls_show_only_one_counter_until_opened(int count, string label)
    {
        _wpf.Ui.Invoke(() =>
        {
            var message = WithTools();
            var calls = message.ToolRounds[0].Calls;
            calls.Clear();
            for (var i = 0; i < count; i++)
            {
                calls.Add(new ToolCallRecord
                {
                    Name = i % 2 == 0 ? "run_powershell" : "read_file",
                    Status = ToolCallStatus.Pending, ArgumentsJson = """{"command":"long command"}"""
                });
            }
            var view = ChatMessageViews.CreateAssistant(Window(), message);
            var step = Assert.IsType<Expander>(Assert.Single(view.ToolsHost.Children.Cast<UIElement>()));
            var header = Assert.IsType<TextBlock>(step.Header);
            Assert.Equal(label, header.Text);
            Assert.True(header.FontSize < ChatFonts.BodySize);
            calls[0].Status = ToolCallStatus.Running;
            view.UpdateTools(message);
            Assert.Same(header, step.Header);
            Assert.False(step.IsExpanded);
            Assert.Null(step.Content);
            step.IsExpanded = true;
            calls[0].Status = ToolCallStatus.Done;
            calls[0].Success = true;
            view.UpdateTools(message);
            Assert.True(step.IsExpanded);
            step.IsExpanded = false;
            message.ToolRounds.Add(new ToolRound { Calls = [new ToolCallRecord { Name = "x", Status = ToolCallStatus.Running }] });
            view.UpdateTools(message);
            Assert.Same(step, Assert.Single(view.ToolsHost.Children.Cast<UIElement>()));
            Assert.False(step.IsExpanded);
            Assert.StartsWith((count + 1) + " ", Assert.IsType<TextBlock>(step.Header).Text, StringComparison.Ordinal);
            return true;
        });
    }

    [Fact]
    public void A_running_agent_stays_closed_and_its_domain_warning_remains_accessible()
    {
        _wpf.Ui.Invoke(() =>
        {
            var message = WithTools();
            var call = message.ToolRounds[0].Calls[0];
            var blocked = new ToolCallRecord
            {
                Name = "download_file", Status = ToolCallStatus.Failed,
                ArgumentsJson = """{"url":"https://example.test/a"}""",
                ResultPreview = DomainList.BlockedMarker + " example.test"
            };
            call.Name = "init_agent";
            call.NestedAgent = new AgentRunRecord { Status = AgentRunStatus.Running,
                ToolRounds = [new ToolRound { Calls = [blocked] }] };
            var view = ChatMessageViews.CreateAssistant(Window(), message);
            var step = Assert.IsType<Expander>(view.ToolsHost.Children[0]);
            Assert.False(step.IsExpanded);
            var notice = Assert.IsType<Border>(view.ToolsHost.Children[1]);
            Assert.Single(Assert.IsType<StackPanel>(notice.Child).Children.OfType<Button>());
            step.IsExpanded = true;
            var body = Assert.IsType<StackPanel>(step.Content);
            var nested = Assert.Single(body.Children.OfType<Expander>(), row => row.Tag == call.NestedAgent);
            Assert.False(nested.IsExpanded);
            Assert.Null(nested.Content);
            nested.IsExpanded = true;
            var timeline = Assert.IsType<StackPanel>(Assert.IsType<StackPanel>(nested.Content).Children[^1]);
            var group = Assert.Single(timeline.Children.OfType<Expander>());
            group.IsExpanded = true;
            var detail = Assert.Single(Assert.IsType<StackPanel>(group.Content).Children.OfType<Expander>());
            detail.IsExpanded = true;
            var output = DetailFields(detail)[1];
            call.NestedAgent.ToolRounds[0].Calls.Add(new ToolCallRecord { Name = "read_file", Status = ToolCallStatus.Running });
            view.UpdateTools(message);
            Assert.Same(nested, Assert.Single(body.Children.OfType<Expander>(), row => row.Tag == call.NestedAgent));
            Assert.True(nested.IsExpanded);
            Assert.Equal(2, Assert.IsType<StackPanel>(group.Content).Children.Count);
            Assert.Same(output, DetailFields(detail)[1]);
            Assert.Same(notice, view.ToolsHost.Children[1]);
            return true;
        });
    }

    [Fact]
    public void Reopening_the_list_shows_the_state_it_has_now()
    {
        _wpf.Ui.Invoke<object?>(() =>
        {
            var message = WithTools();
            var view = ChatMessageViews.CreateAssistant(Window(), message);
            var expander = (Expander)view.ToolsHost.Children[0];
            expander.IsExpanded = true;
            var first = expander.Content;

            // Второй вызов добавляется к уже открытой группе.
            message.ToolRounds[0].Calls.Add(new ToolCallRecord
            {
                Id = "c2",
                Name = "powershell",
                ArgumentsJson = "{}",
                Status = ToolCallStatus.Done,
                Success = true
            });

            view.UpdateTools(message);
            Assert.Same(first, expander.Content);

            var body = Assert.IsType<StackPanel>(expander.Content);
            Assert.Equal(message.ToolRounds[0].Calls, body.Children.OfType<Expander>().Select(row => row.Tag));
            return null;
        });
    }

    [Fact]
    public void The_price_breakdown_is_filled_only_when_it_is_shown()
    {
        _wpf.Ui.Invoke<object?>(() =>
        {
            var message = WithTools();
            message.Status = AssistantStatus.Complete;
            message.Cost = new VeniceCost { Usd = 0.15m, HasData = true };
            message.ModelCost = new VeniceCost { Usd = 0.02m, HasData = true };

            var view = ChatMessageViews.CreateAssistant(Window(), message);
            var tip = Assert.IsAssignableFrom<ToolTip>(view.CostChip.ToolTip);

            Assert.Empty(Labels(tip));

            CostBreakdownTooltip.Fill(tip, Window(), message);
            Assert.NotEmpty(Labels(tip));
            return null;
        });
    }

    /// <summary>Подписи строк разбивки, какими они лежат в дереве подсказки.</summary>
    private static List<string> Labels(ToolTip tip)
    {
        var found = new List<string>();
        Walk(tip.Content as DependencyObject);
        return found;

        void Walk(DependencyObject? node)
        {
            switch (node)
            {
                case null:
                    return;
                case TextBlock text when !string.IsNullOrWhiteSpace(text.Text):
                    found.Add(text.Text);
                    return;
                case Panel panel:
                    foreach (UIElement child in panel.Children)
                    {
                        Walk(child);
                    }

                    return;
                case Border border:
                    Walk(border.Child);
                    return;
            }
        }
    }
}

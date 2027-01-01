using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Amarin.Core;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class SessionRailPanelTests
{
    private readonly WpfFixture _wpf;

    public SessionRailPanelTests(WpfFixture wpf) => _wpf = wpf;

    private static IEnumerable<Button> CategoryRows(SessionRailPanel panel) =>
        panel.ContextParts.Children.OfType<Border>().SelectMany(frame =>
            Assert.IsType<StackPanel>(frame.Child).Children.OfType<Button>());

    [Fact]
    public void Categories_keep_distinct_colors_and_open_their_own_context()
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = new SessionRailPanel();
            var parts = Enum.GetValues<ContextBucket>()
                .Select(b => new SessionRailContextPart(SessionRailPanel.Category(b), 10)).ToList();
            panel.ShowSession(SessionRailSnapshot.Empty with { Context = new SessionRailContext(80, 100, parts) });
            Arrange(panel);
            Assert.Equal(parts.Count, parts.Select(part => SessionRailPanel.ColorKey(part.Category)).Distinct().Count());
            var selected = new List<ContextBucket>();
            panel.InspectRequested += bucket => selected.Add(bucket!.Value);
            foreach (var button in CategoryRows(panel))
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Assert.Equal(Enum.GetValues<ContextBucket>().Order(), selected.Order());
            return true;
        });
    }

    [Fact]
    public void The_rail_collects_successful_file_changes_and_nested_agents()
    {
        var round = new ToolRound
        {
            Calls =
            [
                new ToolCallRecord
                {
                    Name = "init_agent", Success = true,
                    NestedAgent = new AgentRunRecord
                    {
                        AgentId = "a1", DisplayName = "agent", Status = AgentRunStatus.Running,
                        ToolRounds = [new ToolRound { Calls =
                        [
                            new ToolCallRecord { Name = "write_file", Success = true, ArgumentsJson = "{\"path\":\"C:\\\\test\\\\created.txt\"}" },
                            new ToolCallRecord { Name = "edit_file", Success = false, ArgumentsJson = "{\"path\":\"C:\\\\test\\\\failed.txt\"}" }
                        ] }]
                    }
                }
            ]
        };
        var agents = new List<SessionRailAgent>();
        var files = new List<SessionRailFile>();

        MainWindow.CollectRailCalls(round, "m:0", agents, files);

        Assert.Single(agents);
        Assert.Equal("a1", agents[0].Id);
        Assert.True(agents[0].IsWorking);
        Assert.Single(files);
        Assert.EndsWith("created.txt", files[0].Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_empty_rail_does_not_invent_context_files_or_agents()
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = new SessionRailPanel { Width = 250 };
            Arrange(panel);

            Assert.Equal(Visibility.Visible, panel.ContextUnavailable.Visibility);
            Assert.Equal(Visibility.Collapsed, panel.ContextBar.Visibility);
            Assert.Equal("0", panel.FilesCount.Text);
            Assert.Equal("0", panel.AgentsCount.Text);
            Assert.Empty(panel.FilesItems.Children);
            Assert.Empty(panel.AgentItems.Children);
            Assert.False(panel.CompactButton.IsEnabled);
            return true;
        });
    }

    [Fact]
    public void The_rail_renders_only_the_supplied_structured_session_snapshot()
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = new SessionRailPanel { Width = 250 };
            var context = new SessionRailContext(
                120,
                1_000,
                [
                    new(SessionRailContextCategory.Conversation, 70),
                    new(SessionRailContextCategory.Tools, 25),
                    new(SessionRailContextCategory.Files, 15),
                    new(SessionRailContextCategory.System, 10)
                ]);
            panel.ShowSession(new SessionRailSnapshot(
                context,
                [
                    new SessionRailAgent("a1", "Research", "anthropic:claude-haiku-5-5", true),
                    new SessionRailAgent("a2", "Review", "zai:glm-5.3-flash", false)
                ],
                [
                    new SessionRailFile(@"C:\work\answer.txt"),
                    new SessionRailFile(@"C:\work\answer.txt"),
                    new SessionRailFile(@"C:\work\report.md")
                ],
                new SessionRailSettings(true, false),
                true));
            Arrange(panel);

            Assert.Equal(Visibility.Collapsed, panel.ContextUnavailable.Visibility);
            Assert.Equal(Visibility.Visible, panel.ContextBar.Visibility);
            Assert.Equal(120, panel.ContextUsedColumn.Width.Value);
            Assert.Equal(880, panel.ContextFreeColumn.Width.Value);
            Assert.Equal(2, panel.ContextParts.Children.OfType<Border>().Count());
            var rows = CategoryRows(panel).Select(button => (Grid)button.Content).ToArray();
            Assert.Equal(4, rows.Length);
            Assert.Equal("70", rows[0].Children.OfType<TextBlock>().Skip(1).First().Text);
            var shares = rows.Select(row => row.Children.OfType<TextBlock>().Last().Text).ToArray();
            Assert.Equal((70d / 120).ToString("P0", System.Globalization.CultureInfo.CurrentCulture), shares[0]);
            Assert.DoesNotContain(shares, share => share.Contains('≈'));

            var agentName = ((Grid)panel.AgentItems.Children[0]).Children.OfType<TextBlock>().First().Text;
            Assert.Equal(VeniceModelCatalog.GetDisplayName("anthropic:claude-haiku-5-5"), agentName);
            Assert.Equal("2", panel.FilesCount.Text);
            Assert.Equal(2, panel.FilesItems.Children.Count);
            Assert.Equal("2", panel.AgentsCount.Text);
            Assert.Equal(2, panel.AgentItems.Children.Count);
            Assert.True(panel.ComputerToggle.IsChecked);
            Assert.False(panel.BrowserToggle.IsChecked);
            Assert.True(panel.CompactButton.IsEnabled);
            return true;
        });
    }

    [Fact]
    public void The_same_agents_keep_their_rows_so_the_working_sign_does_not_restart()
    {
        _wpf.Ui.Invoke(() =>
        {
            // Панель обновляется на каждое событие инструментов; агенты при этом чаще всего те же.
            var panel = new SessionRailPanel();
            static SessionRailSnapshot Snapshot(bool working) => new(
                null, [new SessionRailAgent("a1", "agent", "claude-haiku-5-5", working)], [new SessionRailFile(@"C:\work\a.txt")],
                new(false, false), false);

            panel.ShowSession(Snapshot(working: true));
            var agentRow = panel.AgentItems.Children[0];
            var fileRow = panel.FilesItems.Children[0];
            panel.ShowSession(Snapshot(working: true));

            Assert.Same(agentRow, panel.AgentItems.Children[0]);
            Assert.Same(fileRow, panel.FilesItems.Children[0]);

            panel.ShowSession(Snapshot(working: false));

            Assert.NotSame(agentRow, panel.AgentItems.Children[0]);
            Assert.Equal("1", panel.AgentsCount.Text);
            return true;
        });
    }

    [Fact]
    public void A_long_agent_list_remains_available_in_the_scrollable_panel()
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = new SessionRailPanel { Width = 250, Height = 300 };
            var agents = Enumerable.Range(0, 30)
                .Select(i => new SessionRailAgent("a" + i, "agent", "", false)).ToArray();
            panel.ShowSession(new SessionRailSnapshot(null, agents, [], new(false, false), false));
            panel.Measure(new Size(250, 300));
            panel.Arrange(new Rect(0, 0, 250, 300));
            panel.UpdateLayout();

            Assert.Equal(30, panel.AgentItems.Children.Count);
            Assert.Equal(Visibility.Visible, panel.AgentsCard.Visibility);
            Assert.True(panel.RailScroll.ScrollableHeight > 0);
            return true;
        });
    }

    [Fact]
    public void Local_settings_and_compaction_are_returned_to_the_session_owner()
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = new SessionRailPanel { Width = 250 };
            var changes = new List<SessionRailSettings>();
            var requests = new List<SessionRailCompactRequestedEventArgs>();
            var asked = new List<SessionRailCompactOptions>();
            panel.SettingsChanged += (_, e) => changes.Add(e.Settings);
            panel.CompactionRequested += (_, e) => requests.Add(e);
            panel.ShowSession(new SessionRailSnapshot(
                new SessionRailContext(800, 1_000, []), [], [], new SessionRailSettings(false, false), true, false,
                new SessionRailCompaction("grok-4-6", null, options =>
                {
                    asked.Add(options);
                    return options.KeepMessages > 10 ? null : new SessionRailCompactPreview(options.CompactFirst ? 200 : 300, 6, 16);
                })));
            Arrange(panel);

            panel.BrowserToggle.IsChecked = true;
            Click(panel.CompactButton);

            // Экран сжатия встаёт на место карточек, а не раскрывает список под кнопкой.
            Assert.Equal(Visibility.Visible, panel.CompactView.Visibility);
            Assert.Equal(Visibility.Collapsed, panel.CardsPanel.Visibility);
            Assert.Equal("10", panel.KeepValue.Text);
            Assert.True(panel.CompactFirstToggle.IsChecked);
            Assert.Equal("grok-4-6", panel.CompactModelField.SelectedModelId);

            Assert.Equal(200, panel.CompactKeptColumn.Width.Value);
            Assert.Equal(600, panel.CompactHatchColumn.Width.Value);
            Assert.Equal(
                Loc.Format("S.SessionRail.CompactFrees", 0.75.ToString("P0", System.Globalization.CultureInfo.CurrentCulture)),
                panel.CompactFrees.Text);
            Assert.Equal(Loc.Format("S.SessionRail.CompactKeepHint", 6, 16), panel.KeepHint.Text);

            panel.CompactFirstToggle.IsChecked = false;
            Assert.Equal(300, panel.CompactKeptColumn.Width.Value);
            Click(panel.KeepMoreButton);
            Assert.Equal("11", panel.KeepValue.Text);
            Assert.False(panel.CompactRunButton.IsEnabled);
            Assert.Equal(Loc.Get("S.Compact.Nothing"), panel.KeepHint.Text);
            Assert.Equal(0, panel.CompactHatchColumn.Width.Value);
            Assert.Equal(Visibility.Collapsed, panel.CompactFrees.Visibility);
            Click(panel.KeepLessButton);
            Click(panel.KeepLessButton);
            Assert.True(panel.CompactRunButton.IsEnabled);

            panel.CompactInstructionsBox.Text = "  keep the paths  ";
            Click(panel.CompactRunButton);

            Assert.Single(changes);
            Assert.Equal(new SessionRailSettings(false, true), changes[0]);
            var request = Assert.Single(requests);
            Assert.Equal(new SessionRailCompactOptions(9, false), request.Options);
            Assert.Equal("grok-4-6", request.ModelId);
            Assert.Equal("keep the paths", request.Instructions);
            Assert.Equal(new SessionRailCompactOptions(9, false), asked[^1]);
            Assert.Equal(Visibility.Visible, panel.CompactView.Visibility);
            Assert.Equal(Visibility.Collapsed, panel.CardsPanel.Visibility);
            return true;
        });
    }

    [Fact]
    public void The_compaction_bar_fills_its_width_and_the_hatch_follows_the_keep_count()
    {
        _wpf.Ui.Invoke(() =>
        {
            var session = new ChatSession();
            var message = new string('x', 1_500);
            for (var i = 0; i < 16; i++)
            {
                var role = i % 2 == 0 ? "user" : "assistant";
                session.Messages.Add(new ChatDisplayMessage { Id = $"m{i}", Role = role, Text = message });
                session.ApiMessages.Add(new ChatMessage { Role = role, Content = ChatContent.Text(message) });
            }

            var used = ContextGauge.Measure(session, "", (VeniceModelInfo?)null).Used;
            var context = new SessionRailContext(used, 200_000, []);
            Assert.InRange(context.Fraction, 0.01, 0.05);
            var panel = new SessionRailPanel { Width = 250 };
            panel.ShowSession(new SessionRailSnapshot(context, [], [], new(false, false), true,
                Compaction: new SessionRailCompaction("grok-4-6", null, options =>
                    ContextGauge.PreviewCompaction(session, new CompactionOptions(options.KeepMessages, options.CompactFirst), used) is { } preview
                        ? new SessionRailCompactPreview(preview.UsedAfter, preview.CompactedMessages, preview.TotalMessages, preview.TokensToCompact)
                        : null)));
            Click(panel.CompactButton);
            Arrange(panel);

            var width = panel.CompactBar.ActualWidth;
            Assert.True(width > 0);
            // Из восьми равных обменов три уйдут в сводку при сохранении десяти сообщений.
            Assert.InRange(panel.CompactHatch.ActualWidth, width * 3 / 8 - 1, width * 3 / 8 + 1);
            Assert.Equal(width, panel.CompactKeptColumn.ActualWidth + panel.CompactHatch.ActualWidth, 1);

            Click(panel.KeepMoreButton);
            Click(panel.KeepMoreButton);
            Arrange(panel);

            Assert.Equal("12", panel.KeepValue.Text);
            Assert.InRange(panel.CompactHatch.ActualWidth, width / 4 - 1, width / 4 + 1);
            Assert.Equal(width, panel.CompactKeptColumn.ActualWidth + panel.CompactHatch.ActualWidth, 1);
            return true;
        });
    }

    [Theory]
    [InlineData(true, 230)]
    [InlineData(false, 175)]
    public void Compaction_keeps_the_preview_while_working_then_displays_the_result(bool success, int expectedSolid)
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = new SessionRailPanel { Width = 250 };
            var idle = new SessionRailSnapshot(new SessionRailContext(800, 1000, []), [], [], new(false, false), true,
                Compaction: new SessionRailCompaction("grok-4-6", null, _ => new SessionRailCompactPreview(200, 6, 16, 625)),
                SessionId: "s");
            panel.ShowSession(idle);
            Arrange(panel);
            Click(panel.CompactButton);
            panel.ShowSession(idle with { CanCompact = false, IsCompacting = true });

            Assert.True(panel.IsCompactOpen);
            Assert.False(panel.CompactRunButton.IsEnabled);
            Assert.Equal(625, panel.CompactHatchColumn.Width.Value);

            var actual = success ? new SessionRailContext(230, 1000, []) : idle.Context;
            panel.ShowSession(idle with { Context = actual, IsCompacted = success, CanCompact = !success });
            var animations = UiMotion.Enabled;
            try
            {
                UiMotion.Enabled = false;
                panel.CompleteCompaction(success);
            }
            finally
            {
                UiMotion.Enabled = animations;
            }

            Assert.Equal(expectedSolid, panel.CompactKeptColumn.Width.Value);
            Assert.Equal(success ? 0 : 625, panel.CompactHatchColumn.Width.Value);
            Assert.Equal(Visibility.Collapsed, panel.CompactTransition.Visibility);

            panel.ShowSession(idle with { SessionId = "other" });
            Assert.False(panel.IsCompactOpen);
            return true;
        });
    }

    [Fact]
    public void The_inheritance_toggle_is_local_and_keeps_availability()
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = new SessionRailPanel { Width = 250 };
            SessionRailSettings? changed = null;
            panel.SettingsChanged += (_, e) => changed = e.Settings;
            panel.ShowSession(new SessionRailSnapshot(
                null, [], [], new SessionRailSettings(true, true, false, true, false), false));
            Arrange(panel);

            Assert.False(panel.InheritAgentToggle.IsChecked);
            Assert.False(panel.ComputerToggle.IsEnabled);
            Assert.True(panel.BrowserToggle.IsEnabled);

            panel.InheritAgentToggle.IsChecked = true;

            Assert.NotNull(changed);
            Assert.True(changed!.InheritAgentEnabled);

            // Переключатель наследования меняет только своё поле: доступы и их флаги остаются.
            Assert.True(changed.ComputerEnabled);
            Assert.True(changed.BrowserEnabled);
            Assert.False(changed.ComputerAvailable);
            Assert.True(changed.BrowserAvailable);
            return true;
        });
    }

    [Fact]
    public void The_compaction_screen_goes_back_and_offers_undo_only_for_a_compacted_chat()
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = new SessionRailPanel { Width = 250 };
            var undone = 0;
            panel.CompactionUndoRequested += (_, _) => undone++;
            panel.ShowSession(new SessionRailSnapshot(null, [], [], new SessionRailSettings(false, false), true));
            Arrange(panel);

            Click(panel.CompactButton);
            Assert.Equal(Visibility.Collapsed, panel.CompactUndoButton.Visibility);
            Click(panel.CompactBackButton);
            Assert.Equal(Visibility.Visible, panel.CardsPanel.Visibility);

            panel.ShowSession(new SessionRailSnapshot(null, [], [], new SessionRailSettings(false, false), true, true));
            Click(panel.CompactButton);
            Assert.Equal(Visibility.Visible, panel.CompactUndoButton.Visibility);
            Click(panel.CompactUndoButton);
            Assert.Equal(1, undone);
            Assert.Equal(Visibility.Collapsed, panel.CompactView.Visibility);

            // Чат занялся ответом: экран сжатия закрывается сам.
            panel.ShowSession(new SessionRailSnapshot(null, [], [], new SessionRailSettings(false, false), true));
            Click(panel.CompactButton);
            panel.ShowSession(new SessionRailSnapshot(null, [], [], new SessionRailSettings(false, false), false));
            Assert.Equal(Visibility.Collapsed, panel.CompactView.Visibility);
            return true;
        });
    }

    [Fact]
    public void A_file_row_asks_the_owner_to_show_the_file_and_cards_carry_no_empty_notes()
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = new SessionRailPanel { Width = 250 };
            var opened = new List<string>();
            panel.FileOpenRequested += (_, e) => opened.Add(e.Path);
            panel.ShowSession(new SessionRailSnapshot(
                null, [], [new SessionRailFile(@"C:\work\report.md")], new(false, false), false));
            Arrange(panel);

            Click((Button)panel.FilesItems.Children[0]);

            Assert.Equal([@"C:\work\report.md"], opened);

            // Пустые карточки состоят из заголовка и счётчика: пояснений в них нет.
            panel.ShowSession(SessionRailSnapshot.Empty);
            Arrange(panel);
            Assert.Null(panel.FindName("FilesEmpty"));
            Assert.Null(panel.FindName("AgentsEmpty"));
            return true;
        });
    }

    /// <summary>Снимки для просмотра глазами: <c>AMARIN_RAIL_SHOTS=&lt;папка&gt;</c>; обычный прогон ничего не пишет.</summary>
    [Fact]
    public void Write_shots_when_requested()
    {
        var directory = Environment.GetEnvironmentVariable("AMARIN_RAIL_SHOTS");
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        _wpf.Ui.Invoke(() =>
        {
            var previous = ThemeManager.Current.Theme;
            try
            {
                foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
                {
                    ThemeManager.Apply(theme);
                    var panel = new SessionRailPanel { Width = 250 };
                    panel.ShowSession(new SessionRailSnapshot(
                        new SessionRailContext(74_000, 2_000_000,
                        [
                            new(SessionRailContextCategory.Conversation, 41_000),
                            new(SessionRailContextCategory.Tools, 22_000),
                            new(SessionRailContextCategory.Files, 6_000),
                            new(SessionRailContextCategory.System, 5_000)
                        ]),
                        [
                            new SessionRailAgent("a1", "agent", "anthropic:claude-haiku-5-5", true),
                            new SessionRailAgent("a2", "agent", "zai:glm-5.3-flash", false)
                        ],
                        [
                            new SessionRailFile(@"C:\work\report.md"),
                            new SessionRailFile(@"C:\work\a-very-long-file-name-for-the-narrow-column.xlsx")
                        ],
                        new SessionRailSettings(true, false),
                        true,
                        true,
                        new SessionRailCompaction("anthropic:claude-haiku-5-5", null,
                            options => new SessionRailCompactPreview(options.CompactFirst ? 28_000 : 31_000, 34, 44))));
                    Arrange(panel);
                    var background = (Brush)Application.Current.Resources["Bg.Window"];
                    var name = theme.ToString().ToLowerInvariant();
                    Save(panel, Path.Combine(directory, $"rail-{name}.png"), background);

                    Click(panel.CompactButton);
                    Arrange(panel);
                    Save(panel, Path.Combine(directory, $"compact-{name}.png"), background);
                }
            }
            finally
            {
                ThemeManager.Apply(previous);
            }

            return true;
        });
    }

    private static void Save(FrameworkElement element, string path, Brush background)
    {
        const double scale = 2;
        var width = element.ActualWidth;
        var height = element.ActualHeight;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            var area = new Rect(0, 0, width, height);
            context.DrawRectangle(background, null, area);
            context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, area);
        }

        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void Click(System.Windows.Controls.Primitives.ButtonBase button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    [Fact]
    public void Unknown_and_exceeded_context_limits_do_not_break_the_panel()
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = new SessionRailPanel { Width = 250 };
            panel.ShowSession(new SessionRailSnapshot(new SessionRailContext(100, 0, []), [], [], new(false, false), false));
            Assert.Equal(Visibility.Collapsed, panel.ContextBar.Visibility);
            panel.ShowSession(new SessionRailSnapshot(new SessionRailContext(120, 100, []), [], [], new(false, false), false));
            Assert.Equal(100, panel.ContextUsedColumn.Width.Value);
            Assert.Equal(0, panel.ContextFreeColumn.Width.Value);
            return true;
        });
    }

    [Fact]
    public void Negative_context_numbers_are_rejected()
    {
        var context = new SessionRailContext(-1, 100, []);
        Assert.Throws<ArgumentOutOfRangeException>(() => _wpf.Ui.Invoke(() =>
        {
            new SessionRailPanel().ShowSession(new SessionRailSnapshot(context, [], [], new SessionRailSettings(false, false), false));
            return true;
        }));
    }

    private static void Arrange(SessionRailPanel panel)
    {
        panel.Height = 800;
        panel.Measure(new Size(250, 800));
        panel.Arrange(new Rect(0, 0, 250, 800));
        panel.UpdateLayout();
    }
}

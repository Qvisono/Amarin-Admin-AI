using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Amarin.Core;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// Раздел D, 1.38.0-beta.4, на живом окне со службами: панель сеанса и пустой чат, место кнопки
/// «В начало», цена чата при переходе между чатами, значки сжатых сообщений, профиль по аватару.
/// </summary>
[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class SectionDWindowTests : IDisposable
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly WpfFixture _wpf;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "amarin-section-d-" + Guid.NewGuid().ToString("N"));

    public SectionDWindowTests(WpfFixture wpf) => _wpf = wpf;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static object? Call(MainWindow window, string method, params object?[] args) =>
        typeof(MainWindow).GetMethods(Hidden)
            .Single(m => m.Name == method && m.GetParameters().Length == args.Length)
            .Invoke(window, args);

    private static List<ChatMessageHost> Hosts(MainWindow window) =>
        (List<ChatMessageHost>)typeof(MainWindow).GetField("_messageHosts", Hidden)!.GetValue(window)!;

    private static T Named<T>(MainWindow window, string name) where T : class => (T)window.FindName(name)!;

    private static ChatSession Chat(string id, int turns, decimal cost)
    {
        var session = new ChatSession { Id = id, Title = id, CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now };
        for (var i = 1; i <= turns; i++)
        {
            session.Messages.Add(new ChatDisplayMessage { Id = "u" + i, Role = "user", Text = "q" + i, CreatedAt = DateTime.Now });
            session.Messages.Add(new ChatDisplayMessage
            {
                Id = "a" + i, Role = "assistant", Text = "a" + i, Status = AssistantStatus.Complete, CreatedAt = DateTime.Now,
                Cost = cost > 0m ? new VeniceCost { Usd = cost, HasData = true } : null
            });
            session.ApiMessages.Add(new ChatMessage { Role = "user", Content = ChatContent.Text("q" + i) });
            session.ApiMessages.Add(new ChatMessage { Role = "assistant", Content = ChatContent.Text("a" + i) });
        }

        return session;
    }

    private T With<T>(Func<MainWindow, AppServices, T> body, double width = 1100) => _wpf.Ui.Invoke(() =>
    {
        var services = UiServices.Build(_root, "k", new HttpClientHandler());
        var window = new MainWindow
        {
            Width = width,
            Height = 760,
            Left = -32000,
            Top = 0,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        window.AttachServices(services);
        window.Show();
        try
        {
            return body(window, services);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void Capture_the_context_drawer_and_steps_when_requested()
    {
        var target = Environment.GetEnvironmentVariable("AMARIN_CONTEXT_SHOTS");
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        Directory.CreateDirectory(target);
        With((window, services) =>
        {
            var oldTheme = ThemeManager.Current.Theme;
            var motion = UiMotion.Enabled;
            try
            {
                UiMotion.Enabled = false;
                var session = Chat("timeline", 1, .08m);
                session.Title = "Вставка в чат без фокуса";
                session.Messages[0].Text = "Хорошо, выполняй план. Заодно сделай поддержку Shift+Insert.";
                var answer = session.Messages[1];
                answer.Text = "Добавил вставку без фокуса в поле. **Ctrl+V** и **Shift+Insert** работают с текстом и вложениями.";
                answer.ResolvedModelId = "grok-4-6";
                answer.Duration = TimeSpan.FromSeconds(47);
                var totals = new[] { 9600, 18800, 24600, 31900, 35400, 36600, 37200, 39700, 43800, 46400,
                    51800, 52500, 53100, 54900, 57400, 57700, 59100, 60500, 61400, 62700, 64600, 68200, 75100, 78000 };
                answer.PromptSamples = totals.Select((tokens, i) => new PromptSample(tokens, (int)(tokens * .95),
                    i switch { 0 => null, < 9 => "read_file", < 12 => "search_content", < 16 => "run_powershell",
                        < 20 => "edit_file", _ => "run_powershell" })).ToList();
                session.ApiMessages = [new ChatMessage { Role = "user", Content = ChatContent.Text(session.Messages[0].Text) }];
                void Step(string note, string name, string args, string result, int size)
                {
                    var id = Guid.NewGuid().ToString();
                    answer.ToolRounds.Add(new ToolRound
                    {
                        ModelNote = note,
                        Calls = [new ToolCallRecord { Name = name, ArgumentsJson = args, Id = id, Status = ToolCallStatus.Done,
                            Success = true, ResultPreview = result, Duration = TimeSpan.FromSeconds(1) }]
                    });
                    session.ApiMessages.Add(new ChatMessage { Role = "assistant", Content = ChatContent.Text(note),
                        ToolCalls = [new ToolCall { Id = id, Function = new FunctionCall { Name = name, Arguments = args } }] });
                    session.ApiMessages.Add(new ChatMessage { Role = "tool", Name = name, ToolCallId = id,
                        Content = ChatContent.Text(string.Concat(Enumerable.Repeat(result + "\n", size))) });
                }
                Step("", "read_file", """{"path":"MainWindow.xaml.cs"}""", "Window_PreviewKeyDown", 940);
                Step("", "search_content", """{"query":"MessageTextBox"}""", "MainWindow.xaml.cs", 220);
                Step("", "read_file", """{"path":"MainWindow.Attachments.cs"}""", "TryPasteAttachmentFromClipboard", 270);
                Step("Вношу изменения в обработчик клавиш и добавляю тест.", "edit_file",
                    """{"path":"MainWindow.xaml.cs","old_string":"Paste();","new_string":"TryPaste();"}""", "MainWindow.xaml.cs", 44);
                Step("", "write_file", """{"path":"PasteWithoutFocusTests.cs"}""", "PasteWithoutFocusTests.cs", 20);
                Step("Запускаю сборку и новые тесты.", "run_powershell", """{"command":"dotnet build -c Release"}""", "Build succeeded.", 270);
                Step("Новые тесты прошли. Проверяю весь набор тестов клавиатуры.", "run_powershell",
                    """{"command":"dotnet test -c Release --no-build"}""", "Passed  ·  28 tests", 280);
                session.ApiMessages.Add(new ChatMessage { Role = "assistant", Content = ChatContent.Text(answer.Text) });
                session.LastPromptTokens = 78000;
                session.LastPromptTokensApiIndex = session.ApiMessages.Count - 1;
                services.ChatStore.Save(session);
                services.ChatStore.Flush();
                foreach (var (theme, language, width) in new[] { (AppTheme.Dark, "ru", 1500), (AppTheme.Light, "en", 1360), (AppTheme.Dark, "ru", 850) })
                {
                    ThemeManager.Apply(theme);
                    LanguageManager.Apply(language);
                    window.Width = width;
                    window.Height = width == 850 ? 535 : 860;
                    Call(window, "OpenChat", "timeline");
                    window.UpdateLayout();
                    void Shot(string suffix)
                    {
                        window.UpdateLayout();
                        UiShotTests.Save((FrameworkElement)window.Content, Path.Combine(target, $"{language}-{width}-{suffix}.png"), null, scale: 1);
                    }
                    Shot("chat");
                    if (width > 850)
                    {
                        var steps = Descendants(window.MessagesPanel).OfType<Expander>().ToArray();
                        steps[0].IsExpanded = true;
                        Shot("expanded");
                        steps[0].IsExpanded = false;
                    }
                    try
                    {
                        ChatFonts.Apply(17, services.Settings.CodeFont);
                        CaptureToolRows(window, target, language, width == 850 ? 390 : 900);
                    }
                    finally
                    {
                        ChatFonts.Apply(services.Settings);
                    }
                    window.ContextButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var rail = window.SessionRail;
                    var current = rail.Inspection!;
                    var data = current with { Usage = current.Usage with { Max = 128000 } };
                    var parts = current.Items.GroupBy(item => SessionRailPanel.Category(item.Bucket))
                        .Select(g => new SessionRailContextPart(g.Key, g.Sum(item => item.Tokens))).OrderByDescending(p => p.Tokens).ToList();
                    rail.ShowSession(new SessionRailSnapshot(new SessionRailContext(data.Usage.Used, 128000, parts) { Inspection = data },
                        [], [new SessionRailFile(@"C:\demo\MainWindow.xaml.cs")], new(true, false), true, SessionId: session.Id));
                    Shot("context");
                    rail.RawButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Shot("raw");
                    var inspector = (ContextInspector)window.ContextOverlay.Content;
                    inspector.ToolsTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Shot("schemas");
                    Call(window, "CloseContextInspector");
                    Call(window, "StartNewChatFromUi");
                }
            }
            finally
            {
                UiMotion.Enabled = motion;
                LanguageManager.Apply(LanguageManager.DefaultCode);
                ThemeManager.Apply(oldTheme);
            }
            return true;
        }, width: 1500);
    }

    private static void CaptureToolRows(MainWindow window, string folder, string language, int width)
    {
        static ToolCallRecord Search(string query, int seconds) => new()
        {
            Name = "search_web", ArgumentsJson = System.Text.Json.JsonSerializer.Serialize(new { query }),
            Status = ToolCallStatus.Done, Success = true, Duration = TimeSpan.FromSeconds(seconds),
            Cost = new VeniceCost { HasData = true, Usd = .0054m },
            ResultPreview = "Keyboard shortcuts in Windows • Microsoft Support"
        };
        var ru = language == "ru";
        var message = new ChatDisplayMessage
        {
            Role = "assistant", ResolvedModelId = "grok-4-6", Status = AssistantStatus.Complete,
            CreatedAt = new DateTime(2026, 12, 29, 20, 9, 0), Duration = TimeSpan.FromSeconds(12),
            Text = ru ? "Чтобы открыть историю буфера обмена, нажмите **Win+V**." : "Press **Win+V** to open clipboard history.",
            ToolRounds =
            [
                new ToolRound
                {
                    ModelNote = ru ? "Сверю сочетания клавиш с документацией Microsoft." : "I’ll check the shortcuts in Microsoft’s documentation.",
                    Calls = [Search("Windows keyboard shortcuts clipboard history", 3),
                        Search("site:support.microsoft.com Windows 11 clipboard settings history synchronization across devices", 4)]
                },
                new ToolRound
                {
                    ModelNote = ru ? "Проверю, где включается история буфера обмена." : "I’ll check where to enable clipboard history.",
                    Calls = [Search("Windows clipboard history settings", 2)]
                }
            ]
        };
        var view = ChatMessageViews.CreateAssistant(window, message);
        var panel = new Border { Child = view.Root, Padding = new Thickness(24, 16, 24, 0), Width = width };
        panel.SetResourceReference(Border.BackgroundProperty, "Bg.Window");
        void Save(string state)
        {
            panel.Measure(new Size(width, double.PositiveInfinity));
            panel.Arrange(new Rect(panel.DesiredSize));
            panel.UpdateLayout();
            UiShotTests.Save(panel, Path.Combine(folder, $"{language}-{width}-{state}.png"), null, scale: 1.25);
        }
        Save("folded");
        var group = view.ToolsHost.Children.OfType<Expander>().First();
        group.IsExpanded = true;
        Save("calls");
        ((StackPanel)group.Content).Children.OfType<Expander>().First().IsExpanded = true;
        Save("details");
    }

    private static void PumpUntil(Func<bool> done)
    {
        if (done()) { return; }
        var wait = System.Diagnostics.Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
        timer.Tick += (_, _) =>
        {
            if (done() || wait.ElapsedMilliseconds > 3000) { frame.Continue = false; }
        };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
    }

    // Для ручной проверки движения WPF пишем только тестовое окно, без рабочего стола и курсора.
    private static void CaptureMotion(MainWindow window, ChatTurnRouter observer, ChatDisplayMessage assistant)
    {
        var path = Environment.GetEnvironmentVariable("AMARIN_CONTEXT_MOTION");
        if (string.IsNullOrWhiteSpace(path)) { return; }
        var root = (FrameworkElement)window.Content;
        window.UpdateLayout();
        var width = (int)root.ActualWidth;
        var height = (int)root.ActualHeight;
        var pixels = new byte[width * height * 4];
        using var output = File.Create(path);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var frameNumber = 0;
        void Record(int milliseconds)
        {
            var end = frameNumber + milliseconds * 30 / 1000;
            while (frameNumber < end)
            {
                PumpUntil(() => clock.Elapsed.TotalMilliseconds >= frameNumber * (1000d / 30));
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(root);
                bitmap.CopyPixels(pixels, width * 4, 0);
                output.Write(pixels);
                frameNumber++;
            }
        }

        observer.ReasoningProgress("Проверяю доступность сети.");
        Call(window, "FlushStreamText");
        Record(700);
        var thought = Descendants(window.MessagesPanel).OfType<Expander>().Single();
        thought.IsExpanded = true;
        Record(500);
        foreach (var piece in new[] { "\nСравниваю ", "ответы двух узлов.", "\nПроверяю ", "разрешение имён." })
        {
            observer.ReasoningProgress(piece);
            Call(window, "FlushStreamText");
            Record(300);
        }
        Record(500);
        thought.IsExpanded = false;
        Record(400);
        var round = new ToolRound
        {
            ModelNote = "Проверю доступ к сети и работу DNS.",
            ThinkingDuration = TimeSpan.FromSeconds(3),
            Calls = [new ToolCallRecord
            {
                Name = "run_powershell", ArgumentsJson = """{"command":"Resolve-DnsName example.com"}""",
                Status = ToolCallStatus.Running
            }]
        };
        assistant.ToolRounds.Add(round);
        observer.OnToolsChanged(assistant);
        Record(700);
        round.Calls[0].Success = true;
        round.Calls[0].Status = ToolCallStatus.Done;
        round.Calls.Add(new ToolCallRecord
        {
            Name = "run_powershell", ArgumentsJson = """{"command":"Test-Connection example.com -Count 2"}""",
            Status = ToolCallStatus.Running
        });
        observer.OnToolsChanged(assistant);
        Record(700);
        round.Calls[1].Success = true;
        round.Calls[1].Status = ToolCallStatus.Done;
        observer.OnToolsChanged(assistant);
        Record(400);
        var step = Descendants(window.MessagesPanel).OfType<Expander>().Single();
        step.IsExpanded = true;
        Record(700);
        var nested = ((StackPanel)step.Content).Children.OfType<Expander>().Single(row => row.Tag is ReasoningTranscript);
        nested.IsExpanded = true;
        Record(1100);
        step.IsExpanded = false;
        Record(500);
        observer.ReasoningProgress("Оба запроса выполнены. Подвожу итог.");
        Call(window, "FlushStreamText");
        Record(700);
        foreach (var piece in new[] { "Интернет ", "доступен. ", "Оба узла ", "ответили ", "без ошибок." })
        {
            assistant.Text += piece;
            observer.OnAssistantText(assistant);
            Call(window, "FlushStreamText");
            Record(200);
        }
        Record(400);
        window.ContextButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Record(1500);
        window.SessionRail.RailClose.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Record(600);
        assistant.ToolRounds.Clear();
        assistant.Reasoning = null;
        assistant.Text = "";
        observer.OnAssistantText(assistant);
        observer.OnToolsChanged(assistant);
        Call(window, "FlushStreamText");
    }

    [Fact]
    public void The_chat_keeps_reasoning_folded_and_readable_during_and_after_streaming()
    {
        With((window, services) =>
        {
            var chat = Chat("live", 1, 0m);
            chat.Title = "Диагностика сети";
            chat.Messages.RemoveAt(1);
            chat.ApiMessages.RemoveAt(1);
            chat.Messages[0].Text = "Проверь интернет";
            services.ChatStore.Save(chat);
            services.ChatStore.Flush();
            Call(window, "OpenChat", chat.Id);
            var session = (ChatSession)typeof(MainWindow).GetField("_session", Hidden)!.GetValue(window)!;
            var turn = window.Turns.TryStart(session, TurnKind.Send, DateTime.Now).Turn!;
            var observer = new ChatTurnRouter(turn, _ => { }, _ => { }, window);
            var assistant = new ChatDisplayMessage
            {
                Id = "live-answer", Role = "assistant", CreatedAt = DateTime.Now,
                Status = AssistantStatus.Streaming, ResolvedModelId = "kimi-k2.5"
            };
            session.Messages.Add(assistant);
            observer.OnAssistantStarted(assistant);
            var view = (AssistantMessageView)typeof(MainWindow).GetField("_liveAssistant", Hidden)!.GetValue(window)!;
            var motion = UiMotion.Enabled;
            try
            {
                UiMotion.Enabled = true;
                CaptureMotion(window, observer, assistant);
                observer.ReasoningProgress("Проверяю доступность сети.");
                Call(window, "FlushStreamText");
                window.UpdateLayout();
                static string Read(Expander section)
                {
                    var doc = Assert.IsAssignableFrom<RichTextBox>(section.Content).Document;
                    return new System.Windows.Documents.TextRange(doc.ContentStart, doc.ContentEnd).Text.TrimEnd();
                }

                var fold = Assert.IsType<Expander>(view.ReasoningSection);
                Assert.False(fold.IsExpanded);
                Assert.Null(fold.Content);
                Assert.Empty(assistant.Text);
                fold.IsExpanded = true;
                window.UpdateLayout();
                Assert.Equal("Проверяю доступность сети.", Read(fold));
                observer.ReasoningProgress("\nСравниваю ответы двух узлов.\nПроверяю разрешение имён.\nСверяю время ответа.\nПодвожу итог.");
                Call(window, "FlushStreamText");
                window.UpdateLayout();
                Assert.StartsWith("Проверяю доступность сети.", Read(fold), StringComparison.Ordinal);
                Assert.EndsWith("Подвожу итог.", Read(fold), StringComparison.Ordinal);
                var target = Environment.GetEnvironmentVariable("AMARIN_CONTEXT_SHOTS");
                if (!string.IsNullOrEmpty(target))
                {
                    Directory.CreateDirectory(target);
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    PumpUntil(() => watch.ElapsedMilliseconds >= 350);
                    UiShotTests.Save((FrameworkElement)window.Content, Path.Combine(target, "ru-live.png"), null, scale: 1);
                }

                var reveal = Assert.IsType<StepReveal>(fold.Template.FindName("StepBody", fold));
                // Без съёмки первый Loaded мог ещё не пройти. До него StepReveal не анимируется.
                PumpUntil(() => reveal.IsLoaded && reveal.ActualHeight > 0);
                fold.IsExpanded = false;
                Assert.True(reveal.HasAnimatedProperties);
                PumpUntil(() => reveal.Visibility == Visibility.Collapsed);
                Assert.Equal(Visibility.Collapsed, reveal.Visibility);
                fold.IsExpanded = true;
                PumpUntil(() => reveal.ActualHeight > 0);
                Assert.True(reveal.ActualHeight > 0);
                fold.IsExpanded = false;
                var longText = new string('a', 2500);
                observer.ReasoningProgress(longText);
                Call(window, "FlushStreamText");
                Assert.False(fold.IsExpanded);
                assistant.Text = "Проверяю DNS.";
                observer.OnAssistantText(assistant);
                Call(window, "FlushStreamText");
                var tools = new ToolRound
                {
                    ModelNote = assistant.Text,
                    Calls = [new ToolCallRecord { Name = "search_web", Status = ToolCallStatus.Running }]
                };
                assistant.Text = "";
                observer.OnAssistantText(assistant);
                assistant.ToolRounds.Add(tools);
                observer.OnToolsChanged(assistant);
                Call(window, "FlushStreamText");
                Assert.Null(view.ReasoningSection);
                var step = Assert.Single(view.ToolsHost.Children.OfType<Expander>());
                Assert.False(step.IsExpanded);
                step.IsExpanded = true;
                var detail = Assert.Single(((StackPanel)step.Content).Children.OfType<Expander>(), row => row.Tag is ReasoningTranscript);
                Assert.False(detail.IsExpanded);
                detail.IsExpanded = true;
                Assert.StartsWith("Проверяю доступность сети.", Read(detail), StringComparison.Ordinal);
                Assert.EndsWith(longText, Read(detail), StringComparison.Ordinal);
                tools.Calls[0].Status = ToolCallStatus.Done;
                tools.Calls[0].Success = true;
                observer.OnToolsChanged(assistant);
                Assert.Same(detail, Assert.Single(((StackPanel)step.Content).Children.OfType<Expander>(), row => row.Tag is ReasoningTranscript));
                Assert.True(detail.IsExpanded);
                step.IsExpanded = false;
                UiMotion.Enabled = false;
                observer.ReasoningProgress("Новая проверка");
                assistant.Text = "Проверка завершена.";
                observer.OnAssistantText(assistant);
                Call(window, "FlushStreamText");
                var summary = Assert.IsType<Expander>(view.ReasoningSection);
                Assert.False(summary.IsExpanded);
                summary.IsExpanded = true;
                Assert.Equal("Новая проверка", Read(summary));
                Assert.Equal(assistant.Text, view.BodyText);
                UiMotion.Enabled = true;
                var first = assistant.Text;
                assistant.Text += " Соединение доступно.";
                observer.OnAssistantText(assistant);
                Call(window, "FlushStreamText");
                var paragraph = Assert.IsType<System.Windows.Documents.Paragraph>(view.Body.Document.Blocks.FirstBlock);
                var runs = paragraph.Inlines.OfType<System.Windows.Documents.Run>().ToArray();
                Assert.Equal(first, runs[0].Text);
                Assert.False(runs[0].Foreground.HasAnimatedProperties);
                Assert.True(runs[^1].Foreground.HasAnimatedProperties);
                Assert.Equal(assistant.Text, string.Concat(runs.Select(run => run.Text)));
                assistant.Status = AssistantStatus.Complete;
                view.ShowFinished(assistant);
                Assert.Same(summary, view.ReasoningSection);
                Assert.True(summary.IsExpanded);
                Assert.Equal("Новая проверка", Read(summary));
                var rebuilt = ChatMessageViews.CreateAssistant(window, assistant);
                var savedFold = Assert.IsType<Expander>(rebuilt.ReasoningSection);
                Assert.False(savedFold.IsExpanded);
                savedFold.IsExpanded = true;
                Assert.Equal("Новая проверка", Read(savedFold));
                var json = System.Text.Json.JsonSerializer.Serialize(session, AppJson.Options);
                Assert.DoesNotContain(longText, json, StringComparison.Ordinal);
                Assert.DoesNotContain(System.Text.Json.JsonSerializer.Serialize("Новая проверка", AppJson.Options), json, StringComparison.Ordinal);
            }
            finally
            {
                UiMotion.Enabled = motion;
                window.FinishTurn(turn);
            }
            return true;
        }, width: 1240);
    }

    [Fact]
    public void The_chat_cost_chip_follows_the_open_chat()
    {
        var (first, second, empty) = With((window, services) =>
        {
            services.ChatStore.Save(Chat("costly", 2, 0.25m));
            services.ChatStore.Save(Chat("cheap", 1, 0.01m));
            services.ChatStore.Save(Chat("free", 1, 0m));
            services.ChatStore.Flush();
            var chip = Named<Border>(window, "ChatCostChip");
            var text = Named<TextBlock>(window, "ChatCostText");

            Call(window, "OpenChat", "costly");
            Assert.Equal(window.Title, window.TitleText.Text);
            Assert.Equal(HorizontalAlignment.Center, window.TitleText.HorizontalAlignment);
            Assert.True(window.ComposerBorder.IsAncestorOf(chip));
            Assert.True(window.ComposerBorder.IsAncestorOf(window.ContextButton));
            var costly = (chip.Visibility, text.Text);
            Call(window, "OpenChat", "cheap");
            var cheap = (chip.Visibility, text.Text);
            Call(window, "OpenChat", "free");
            return (costly, cheap, chip.Visibility);
        });

        Assert.Equal(Visibility.Visible, first.Visibility);
        Assert.Equal(Visibility.Visible, second.Visibility);
        Assert.Equal(ChatFormat.Cost(new VeniceCost { Usd = 0.5m, HasData = true }), first.Text);
        Assert.Equal(ChatFormat.Cost(new VeniceCost { Usd = 0.01m, HasData = true }), second.Text);
        Assert.Equal(Visibility.Collapsed, empty);
    }

    [Theory]
    [InlineData(850, true)]
    [InlineData(1540, false)]
    [InlineData(2400, false)]
    public void The_context_button_opens_a_drawer_even_without_a_free_margin(double width, bool overlay)
    {
        With((window, services) =>
        {
            services.ChatStore.Save(Chat("talk", 2, 0m));
            services.ChatStore.Flush();
            var rail = window.SessionRail;
            var button = window.ContextButton;
            Assert.Equal(Visibility.Collapsed, rail.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ContextBadge.Visibility);
            Call(window, "OpenChat", "talk");
            window.UpdateLayout();
            Assert.Equal(Visibility.Visible, button.Visibility);
            Assert.Equal(Visibility.Collapsed, rail.Visibility);
            var before = window.Chat.ActualWidth;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Assert.Equal(Visibility.Visible, rail.Visibility);
            Assert.Equal(Visibility.Visible, button.Visibility);
            Assert.Equal(overlay, window.RailShade.Visibility == Visibility.Visible);
            Assert.Equal(overlay, before == window.Chat.ActualWidth);
            Assert.NotNull(rail.Inspection);
            Assert.Equal(28d, window.ScrollTopButton.Margin.Right);
            Assert.Equal(66d, window.ChatZoomBadge.Margin.Right);
            rail.RawButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            var raw = Assert.IsType<ContextInspector>(window.ContextOverlay.Content);
            Assert.True(raw.Card.ActualWidth >= 700);
            Assert.True(raw.Parts.ActualWidth >= 210);
            raw.MessagesTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(4, raw.Parts.Items.Count);
            Assert.Equal("q1", raw.Body.Text);
            raw.Next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("a1", raw.Body.Text);
            Call(window, "CloseContextInspector");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => rail.Visibility == Visibility.Collapsed);
            window.UpdateLayout();
            Assert.Equal(Visibility.Collapsed, rail.Visibility);
            Assert.Equal(before, window.Chat.ActualWidth);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Call(window, "StartNewChatFromUi");
            window.UpdateLayout();
            Assert.Equal(Visibility.Collapsed, window.ContextBadge.Visibility);
            Assert.Equal(Visibility.Collapsed, rail.Visibility);
            Assert.Null(rail.Inspection);
            return true;
        }, width);
    }

    [Fact]
    public void Every_compacted_message_carries_an_icon_that_brings_the_original_back()
    {
        var (marked, kept, after, active) = With((window, services) =>
        {
            var session = Chat("compacted", 6, 0m);
            ContextCompaction.Apply(session, ContextCompaction.Plan(session, new CompactionOptions(4, CompactFirst: false))!, "summary");
            services.ChatStore.Save(session);
            services.ChatStore.Flush();
            Call(window, "OpenChat", "compacted");
            foreach (var host in Hosts(window))
            {
                Call(window, "MaterializeHost", host);
            }

            window.UpdateLayout();
            SaveShot(Named<ScrollViewer>(window, "ChatScrollViewer"), "compacted-feed.png");
            var tip = Loc.Get("S.Compact.MessageTip");
            bool Marked(string id) => Hosts(window).Single(host => host.Id == id).Child is Panel panel &&
                                      Descendants(panel).OfType<Border>().Any(border => Equals(border.ToolTip, tip));
            var compacted = new[] { "u2", "a2", "u3", "a3", "u4", "a4" }.All(Marked);
            var untouched = new[] { "u1", "a1", "u5", "a5", "u6", "a6" }.Any(Marked);

            Call(window, "UndoCompaction");
            window.UpdateLayout();
            var open = (ChatSession)typeof(MainWindow).GetField("_session", Hidden)!.GetValue(window)!;
            return (compacted, untouched, Hosts(window).Any(host => Marked(host.Id)), ContextCompaction.IsActive(open));
        });

        Assert.True(marked);
        Assert.False(kept);
        Assert.False(after);
        Assert.False(active);
    }

    [Fact]
    public void A_click_on_the_avatar_or_the_name_opens_the_profile_settings()
    {
        var (avatar, name) = With((window, _) =>
        {
            bool Opens(string element)
            {
                var general = (RadioButton)window.FindSetting("NavGeneral")!;
                general.IsChecked = true;
                var target = Named<FrameworkElement>(window, element);

                // Нажатие обязано быть обработано здесь: иначе окно начинает перетаскивание и
                // отпускание кнопки до аватара не доходит.
                var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
                target.RaiseEvent(press);
                target.RaiseEvent(
                    new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
                var overlay = (FrameworkElement)window.FindSetting("SettingsOverlay")!;
                var opened = press.Handled && overlay.Visibility == Visibility.Visible &&
                             ((RadioButton)window.FindSetting("NavProfile")!).IsChecked == true;
                overlay.Visibility = Visibility.Collapsed;
                return opened;
            }

            return (Opens("AccountAvatar"), Opens("AccountLabels"));
        });

        Assert.True(avatar);
        Assert.True(name);
    }

    [Fact]
    public void The_compaction_price_is_booked_even_when_no_answer_has_a_price()
    {
        var session = Chat("unpriced", 2, 0m);
        var book = typeof(MainWindow).GetMethod("BookCompactCost", BindingFlags.Static | BindingFlags.NonPublic)!;

        var id = (string?)book.Invoke(null, [session, new VeniceCost { Usd = 0.03m, HasData = true }]);

        Assert.Equal("a2", id);
        Assert.Equal(0.03m, session.Messages[^1].Cost!.Usd);
        Assert.Equal(0.03m, session.Messages[^1].CompactCost!.Usd);
        Assert.Equal(0.03m, ChatCost.Total(session));
    }

    /// <summary>Снимок для просмотра глазами: только при <c>AMARIN_RAIL_SHOTS=&lt;папка&gt;</c>.</summary>
    private static void SaveShot(FrameworkElement element, string name)
    {
        var directory = Environment.GetEnvironmentVariable("AMARIN_RAIL_SHOTS");
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name));
        encoder.Save(stream);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child))
            {
                yield return nested;
            }
        }
    }
}

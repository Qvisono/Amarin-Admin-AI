using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Amarin.Core;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class QuickAskReasoningTests(WpfFixture wpf)
{
    [Fact]
    public void Chunks_become_visible_only_after_a_real_line_break()
    {
        wpf.Ui.Invoke(() =>
        {
            var window = CreateWindow();
            try
            {
                var reasoning = "";
                ReasoningPreview? snapshot = null;
                window.PendingText = () => "";
                window.PendingReasoning = () => snapshot;
                window.ShowWaiting();
                var rows = ReasoningRows(window);
                var dots = (WorkDots)window.FindName("PendingDots");

                void Append(string chunk)
                {
                    reasoning += chunk;
                    snapshot = new ReasoningPreview(reasoning, 0);
                    window.RefreshStream();
                }

                Append("Провер");
                Append("ю исходные данные");
                Assert.Empty(rows.Children);
                Assert.Equal(Visibility.Visible, dots.Visibility);

                Append("\r");
                var first = Assert.IsType<TextBlock>(Assert.Single(rows.Children));
                Assert.Equal("Проверю исходные данные", first.Text);
                Append("\n");
                Append("Перенос");
                Append(" второго наблюдения");
                Assert.Same(first, Assert.Single(rows.Children));
                Assert.Equal(Visibility.Collapsed, dots.Visibility);

                Append("\n");
                Assert.Equal(["Проверю исходные данные", "Перенос второго наблюдения"],
                    rows.Children.Cast<TextBlock>().Select(row => row.Text));
                return true;
            }
            finally
            {
                window.Shutdown();
            }
        });
    }

    [Fact]
    public void Long_paragraphs_release_wrapped_rows_and_leave_the_incomplete_tail_unpublished()
    {
        wpf.Ui.Invoke(() =>
        {
            var window = CreateWindow();
            window.Width = 245;
            try
            {
                var text = "";
                ReasoningPreview? snapshot = null;
                window.PendingText = () => "";
                window.PendingReasoning = () => snapshot;
                window.ShowWaiting();
                var rows = ReasoningRows(window);

                foreach (var phrase in new[] { "Уточняю условия ", "и сверяю данные ", "для", " расчёта.", " Хвост" })
                {
                    text += phrase;
                    snapshot = new ReasoningPreview(text, 0);
                    window.RefreshStream();
                }

                var finishedRows = rows.Children.Cast<TextBlock>().ToArray();
                Assert.NotEmpty(finishedRows);
                Assert.DoesNotContain("Хвост", string.Join(" ", finishedRows.Select(row => row.Text)), StringComparison.Ordinal);
                snapshot = new ReasoningPreview(text + "\n", 0);
                window.RefreshStream();

                Assert.StartsWith("Уточняю", finishedRows[0].Text, StringComparison.Ordinal);
                Assert.Equal(text, string.Join(" ", rows.Children.Cast<TextBlock>().Select(row => row.Text)));
                Assert.Same(finishedRows[0], rows.Children[0]);
                return true;
            }
            finally
            {
                window.Shutdown();
            }
        });
    }

    [Fact]
    public async Task A_fast_burst_uses_one_transition_at_a_time_and_never_delays_the_answer()
    {
        await wpf.Ui.Invoke(async () =>
        {
            var motion = UiMotion.Enabled;
            var window = CreateWindow();
            using var cancellation = new CancellationTokenSource();
            var turn = new RunningTurn
            {
                Kind = TurnKind.QuickAsk, Session = new ChatSession(), StartedAt = DateTime.Now, Cancellation = cancellation
            };
            UiMotion.Enabled = true;
            try
            {
                window.Show();
                window.PendingText = () => turn.PendingText;
                window.PendingReasoning = () => turn.PendingReasoning;
                window.ShowWaiting();
                var rows = ReasoningRows(window);
                var viewport = (Canvas)window.FindName("ReasoningViewport");
                var shift = (TranslateTransform)rows.RenderTransform;

                turn.AppendReasoning("Первая готовая строка\n");
                window.RefreshStream();
                var first = Assert.IsType<TextBlock>(Assert.Single(rows.Children));
                for (var i = 1; i <= 30; i++)
                {
                    turn.AppendReasoning($"Строка {i:D2}: Проверка данных и результатов ");
                    window.RefreshStream();
                    turn.AppendReasoning("для локального поиска.\n");
                    window.RefreshStream();
                }

                Assert.True(turn.PendingReasoning!.Start > 0);
                Assert.Same(first, Assert.Single(rows.Children));
                Assert.True(first.HasAnimatedProperties);

                // В переходе одна входящая строка занимает место за границей пяти видимых.
                await WaitUntilAsync(() => shift.HasAnimatedProperties && rows.Children.Count == 6);
                var visible = rows.Children.Cast<TextBlock>().Select(row => row.Text).ToArray();
                Assert.Equal("Первая готовая строка", visible[0]);
                for (var i = 1; i < visible.Length; i++)
                {
                    Assert.StartsWith($"Строка {25 + i:D2}:", visible[i], StringComparison.Ordinal);
                }

                Assert.Equal(5 * ((TextBlock)rows.Children[0]).Height, viewport.Height);
                turn.PendingText = "**Ответ уже виден.**";
                window.RefreshStream();
                Assert.Equal(turn.PendingText, window.ShownText);
                Assert.True(((RichTextBox)window.FindName("Answer")).IsVisible);

                Assert.Equal(Visibility.Collapsed, viewport.Visibility);
                Assert.Empty(rows.Children);
                Assert.False(shift.HasAnimatedProperties);
                return true;
            }
            finally
            {
                window.Shutdown();
                UiMotion.Enabled = motion;
            }
        });
    }

    private static QuickAskWindow CreateWindow() => new()
    {
        Left = -32000, Top = 0, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual
    };

    private static StackPanel ReasoningRows(QuickAskWindow window) => (StackPanel)window.FindName("ReasoningRows");

    private static async Task WaitUntilAsync(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), "Переход не завершился");
            await Task.Delay(12);
        }
    }
}

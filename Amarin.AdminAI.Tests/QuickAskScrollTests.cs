using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class QuickAskScrollTests(WpfFixture wpf)
{
    [Fact]
    public void Quick_answer_uses_the_sidebar_scrollbar_and_the_same_wheel_and_pan_behavior() =>
        WithQuickAsk(quick =>
        {
            quick.ShowFinal(AnswerText, "DeepSeek");
            quick.UpdateLayout();

            var answer = AnswerScroll(quick);
            var main = Application.Current.Windows.OfType<MainWindow>().Single();
            var sidebar = (ScrollViewer)main.FindName("SideBarScrollViewer");
            Assert.Equal(SmoothScroll.GetIsEnabled(sidebar), SmoothScroll.GetIsEnabled(answer));
            Assert.Equal(SmoothScroll.GetPanScroll(sidebar), SmoothScroll.GetPanScroll(answer));
            Assert.False(SmoothScroll.GetDragScroll(answer));
            Assert.Equal(Bar(sidebar).Width, Bar(answer).Width);
            Assert.Equal(7, Bar(answer).ActualWidth);
            Assert.True(answer.ScrollableHeight > 300);

            Assert.True(RaiseWheel(answer, -120));
            Assert.True(SmoothScroll.IsAnimating(answer));

            quick.Reset();
            Assert.False(SmoothScroll.IsAnimating(answer));
        });

    [Fact]
    public void A_quick_answer_follows_the_end_until_the_reader_scrolls_up() =>
        WithQuickAsk(quick =>
        {
            var text = AnswerText;
            quick.PendingText = () => text;
            quick.ShowWaiting();
            quick.RefreshStream();
            quick.UpdateLayout();

            var answer = AnswerScroll(quick);
            Assert.True(answer.ScrollableHeight > 300);
            Assert.Equal(answer.ScrollableHeight, answer.VerticalOffset, 1);

            text += "\n\nЕщё одна строка.";
            quick.RefreshStream();
            quick.UpdateLayout();
            Assert.Equal(answer.ScrollableHeight, answer.VerticalOffset, 1);

            var bar = Bar(answer);
            ScrollBar.PageUpCommand.Execute(null, bar);
            quick.UpdateLayout();
            var offset = answer.VerticalOffset;
            Assert.InRange(offset, 1, answer.ScrollableHeight - 1);
            Assert.Equal(offset, bar.Value, 1);

            text += "\n\nПродолжение ответа.";
            quick.RefreshStream();
            quick.UpdateLayout();
            Assert.Equal(offset, answer.VerticalOffset, 1);
            Assert.Equal(offset, bar.Value, 1);

            Assert.True(RaiseWheel(answer, 120));
            text += "\n\nПоток продолжается во время прокрутки.";
            quick.RefreshStream();
            quick.UpdateLayout();
            Assert.True(SmoothScroll.IsAnimating(answer));
            Assert.InRange(answer.VerticalOffset, 1, offset + 1);
            SmoothScroll.Cancel(answer);
            offset = answer.VerticalOffset;

            quick.ShowFinal(text, "DeepSeek");
            quick.UpdateLayout();
            Assert.Equal(offset, answer.VerticalOffset, 1);
            Assert.Equal(offset, bar.Value, 1);
        });

    private static string AnswerText =>
        string.Join("\n\n", Enumerable.Range(1, 50).Select(i => $"Строка ответа {i}."));

    private static ScrollViewer AnswerScroll(QuickAskWindow quick)
    {
        var answer = (RichTextBox)quick.FindName("Answer");
        return Assert.IsType<ScrollViewer>(answer.Template.FindName("PART_ContentHost", answer));
    }

    private static ScrollBar Bar(ScrollViewer viewer) =>
        Assert.IsType<ScrollBar>(viewer.Template.FindName("PART_VerticalScrollBar", viewer));

    private static bool RaiseWheel(ScrollViewer viewer, int delta)
    {
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
        {
            RoutedEvent = UIElement.PreviewMouseWheelEvent
        };
        Assert.IsAssignableFrom<UIElement>(viewer.Content).RaiseEvent(wheel);
        return wheel.Handled;
    }

    private void WithQuickAsk(Action<QuickAskWindow> body) =>
        wpf.Ui.Invoke(() =>
        {
            var previousMotion = UiMotion.Enabled;
            var quick = new QuickAskWindow { Left = -32000, Top = 0, ShowActivated = false, Topmost = false };
            try
            {
                UiMotion.Enabled = false;
                quick.Show();
                quick.UpdateLayout();
                body(quick);
            }
            finally
            {
                quick.Shutdown();
                UiMotion.Enabled = previousMotion;
            }

            return true;
        });
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Amarin.Core;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class QuickAskMotionTests(WpfFixture wpf)
{
    [Fact]
    public void Only_attachment_and_close_buttons_are_visible_and_enter_submits_during_the_entrance()
    {
        wpf.Ui.Invoke(() =>
        {
            var previousMotion = UiMotion.Enabled;
            var window = OffScreenWindow();
            UiMotion.Enabled = true;
            try
            {
                window.Show();
                var root = (Grid)window.FindName("Root");
                var input = (TextBox)window.FindName("Input");
                var opening = (ScaleTransform)((TransformGroup)root.RenderTransform).Children[0];
                Assert.True(opening.HasAnimatedProperties);
                Assert.Collection(VisibleButtons(root),
                    attach => Assert.Equal(Loc.Get("S.Actions.AttachTitle"), attach.ToolTip),
                    close => Assert.Equal(Loc.Get("S.Common.Close"), close.ToolTip));

                string? sent = null;
                window.Asked += (text, _, _) => sent = text;
                input.Text = "  Проверка Enter  ";
                input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input)!, 0, Key.Enter)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent
                });
                Assert.Equal("Проверка Enter", sent);
                return true;
            }
            finally
            {
                window.Shutdown();
                UiMotion.Enabled = previousMotion;
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_answer_and_its_actions_are_available_immediately_while_motion_settles(bool enabled)
    {
        await wpf.Ui.Invoke(async () =>
        {
            var previousMotion = UiMotion.Enabled;
            var window = OffScreenWindow();
            UiMotion.Enabled = enabled;
            try
            {
                window.Show();
                var answer = (RichTextBox)window.FindName("Answer");
                var rule = (Border)window.FindName("AnswerRule");
                var footer = (Border)window.FindName("Footer");
                var open = (Button)window.FindName("OpenInChatButton");
                var root = (Grid)window.FindName("Root");
                var opening = (ScaleTransform)((TransformGroup)root.RenderTransform).Children[0];
                Assert.Equal(enabled, opening.HasAnimatedProperties);

                var current = "**Ответ**";
                window.PendingText = () => current;
                window.ShowWaiting();
                window.RefreshStream();
                Assert.Equal("**Ответ**", window.ShownText);
                Assert.True(answer.IsVisible);
                Assert.Contains("Ответ", new TextRange(answer.Document.ContentStart, answer.Document.ContentEnd).Text);
                Assert.False(rule.IsHitTestVisible);
                Assert.Equal(enabled, ((ScaleTransform)rule.RenderTransform).HasAnimatedProperties);

                current += " без ожидания.";
                window.RefreshStream();
                Assert.Equal(current, window.ShownText);
                window.ShowFinal(current, "DeepSeek");
                Assert.True(open.IsVisible);
                Assert.Equal(enabled, ((TranslateTransform)footer.RenderTransform).HasAnimatedProperties);
                var clicked = false;
                window.OpenInChatRequested += () => clicked = true;
                open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(clicked);

                await Task.Delay(320);
                Assert.Equal(1, opening.ScaleX);
                Assert.Equal(1, answer.Opacity);
                Assert.Equal(0, rule.Opacity);
                Assert.Equal(1, footer.Opacity);

                window.Reset();
                Assert.False(opening.HasAnimatedProperties);
                Assert.False(((ScaleTransform)rule.RenderTransform).HasAnimatedProperties);
                return true;
            }
            finally
            {
                window.Shutdown();
                UiMotion.Enabled = previousMotion;
            }
        });
    }

    private static QuickAskWindow OffScreenWindow() => new()
    {
        Left = -32000,
        Top = 0,
        ShowActivated = false,
        WindowStartupLocation = WindowStartupLocation.Manual
    };

    private static IEnumerable<Button> VisibleButtons(DependencyObject start)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(start).OfType<FrameworkElement>().Where(element => element.IsVisible))
        {
            if (child is Button button)
            {
                yield return button;
                continue;
            }

            foreach (var nested in VisibleButtons(child))
            {
                yield return nested;
            }
        }
    }
}

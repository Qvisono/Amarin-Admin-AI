using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// Боковая панель перестраивается только когда меняется состав списка. Открытый чат, идущий
/// ход и метка внимания — признаки на уже стоящих строках.
/// </summary>
/// <remarks>
/// Прежде каждое из этих состояний входило в слепок списка, и любое их изменение означало
/// <c>Children.Clear()</c> с пересозданием всех кнопок и их шаблонов. Переключение чата попадало
/// под это правило всегда.
/// </remarks>
[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class ChatListRefreshTests
{
    private readonly WpfFixture _wpf;

    public ChatListRefreshTests(WpfFixture wpf) => _wpf = wpf;

    private static MainWindow Window() =>
        Application.Current.Windows.OfType<MainWindow>().Single();

    private static Button BuildRow(Panel panel, string id)
    {
        var row = new Button
        {
            Style = (Style)panel.FindResource("ChatItem"),
            Content = "Разговор про диски",
            Tag = id
        };

        panel.Children.Add(row);
        return row;
    }

    [Fact]
    public void The_open_chat_is_a_flag_on_the_row_not_a_second_style()
    {
        var (idle, active) = _wpf.Ui.Invoke(() =>
        {
            var panel = (Panel)Window().FindName("ChatListPanel")!;
            var row = BuildRow(panel, "test");
            try
            {
                row.ApplyTemplate();
                var plate = (Border)row.Template.FindName("Bg", row)!;
                var before = plate.Background;

                ChatRowState.SetIsActive(row, true);
                row.UpdateLayout();
                return (before, plate.Background);
            }
            finally
            {
                panel.Children.Remove(row);
            }
        });

        Assert.NotEqual(idle, active);
    }

    [Fact]
    public void The_pulse_is_tied_to_the_state_and_not_to_loading()
    {
        // Вечная анимация заводилась на Loaded самой точки, а Loaded случается и у свёрнутой:
        // на каждой строке списка тикал свой такт, и после каждой перерисовки панели заводился
        // новый их комплект. Проверяется проводка, а не сама анимация: в тестовом окне такты
        // не идут, и снимок в произвольный момент поймал бы что угодно.
        var (ownTriggers, enters, exits) = _wpf.Ui.Invoke(() =>
        {
            var panel = (Panel)Window().FindName("ChatListPanel")!;
            var row = BuildRow(panel, "test");
            try
            {
                row.ApplyTemplate();
                var dot = (FrameworkElement)row.Template.FindName("Working", row)!;

                var pulse = row.Template.Triggers
                    .OfType<Trigger>()
                    .Single(trigger => trigger.Property == ChatRowState.IsWorkingProperty);

                return (dot.Triggers.Count,
                    pulse.EnterActions.OfType<BeginStoryboard>().Count(),
                    pulse.ExitActions.OfType<StopStoryboard>().Count());
            }
            finally
            {
                panel.Children.Remove(row);
            }
        });

        Assert.Equal(0, ownTriggers);
        Assert.Equal(1, enters);
        Assert.Equal(1, exits);
    }

    [Fact]
    public void The_dot_shows_up_only_while_the_chat_answers()
    {
        var (idle, working) = _wpf.Ui.Invoke(() =>
        {
            var panel = (Panel)Window().FindName("ChatListPanel")!;
            var row = BuildRow(panel, "test");
            try
            {
                row.ApplyTemplate();
                var dot = (FrameworkElement)row.Template.FindName("Working", row)!;
                var before = dot.Visibility;

                ChatRowState.SetIsWorking(row, true);
                row.UpdateLayout();
                return (before, dot.Visibility);
            }
            finally
            {
                panel.Children.Remove(row);
            }
        });

        Assert.Equal(Visibility.Hidden, idle);
        Assert.Equal(Visibility.Visible, working);
    }

    [Theory]
    [InlineData("Working")]
    [InlineData("Done")]
    public void Hovering_a_chat_does_not_invalidate_its_title_or_controls(string statusName)
    {
        _wpf.Ui.Invoke(() =>
        {
            var panel = (Panel)Window().FindName("ChatListPanel")!;
            var row = BuildRow(panel, "test");
            try
            {
                row.Content = "Длинное название чата, которое сокращается многоточием";
                ChatRowState.SetIsWorking(row, statusName == "Working");
                ChatRowState.SetNeedsAttention(row, statusName == "Done");
                row.Measure(new Size(184, 34));
                row.Arrange(new Rect(0, 0, 184, 34));

                var title = (TextBlock)row.Template.FindName("Title", row)!;
                var actions = (Button)row.Template.FindName("Actions", row)!;
                var dot = (FrameworkElement)row.Template.FindName(statusName, row)!;
                var titleWidth = title.ActualWidth;
                Assert.Equal(Visibility.Visible, dot.Visibility);

                // Передаём шаблону состояние наведения, не двигая системный указатель.
                var hover = (DependencyPropertyKey)typeof(UIElement)
                    .GetField("IsMouseOverPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                row.SetValue(hover, true);
                AssertLayoutUnchanged();
                Assert.Equal(Visibility.Visible, actions.Visibility);
                Assert.Equal(Visibility.Hidden, dot.Visibility);

                row.ClearValue(hover);
                AssertLayoutUnchanged();
                Assert.Equal(Visibility.Hidden, actions.Visibility);
                Assert.Equal(Visibility.Visible, dot.Visibility);
                return true;

                void AssertLayoutUnchanged()
                {
                    Assert.True(title.IsMeasureValid && title.IsArrangeValid, "Заголовок потребовал новой раскладки");
                    Assert.True(actions.IsMeasureValid && actions.IsArrangeValid, "Кнопка потребовала новой раскладки");
                    Assert.True(dot.IsMeasureValid && dot.IsArrangeValid, "Точка потребовала новой раскладки");
                    Assert.Equal(titleWidth, title.ActualWidth);
                }
            }
            finally
            {
                panel.Children.Remove(row);
            }
        });
    }
}

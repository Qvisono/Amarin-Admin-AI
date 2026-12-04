using System.Windows.Controls;

namespace Amarin.UI;

public partial class QuickAskWindow
{
    private ScrollViewer? _answerScroller;

    private void InitializeAnswerScrolling() =>
        Answer.Loaded += (_, _) => PrepareAnswerScroller();

    private ScrollViewer? PrepareAnswerScroller()
    {
        if (_answerScroller is not null)
        {
            return _answerScroller;
        }

        Answer.ApplyTemplate();
        if (Answer.Template?.FindName("PART_ContentHost", Answer) is not ScrollViewer scroller)
        {
            return null;
        }

        // Тот же хук, что у колонки чатов, на родной прокрутке RichTextBox.
        // Левая кнопка остаётся для выделения текста и работы со ссылками.
        SmoothScroll.SetIsEnabled(scroller, true);
        SmoothScroll.SetPanScroll(scroller, true);
        _answerScroller = scroller;
        return scroller;
    }

    private (double Offset, bool AtEnd)? CaptureAnswerScroll()
    {
        var scroller = PrepareAnswerScroller();
        if (scroller is null)
        {
            return null;
        }

        // Смена FlowDocument обнуляет позицию, даже если в этот момент ещё едет колесо.
        // Возвращаем прежнее смещение до следующего кадра, а инерция продолжает вести своё.
        var interacting = SmoothScroll.IsAnimating(scroller) || SmoothScroll.IsPanScrolling(scroller) ||
                          scroller.IsMouseCaptureWithin;
        var offset = scroller.VerticalOffset;
        return (offset, !interacting && scroller.ScrollableHeight - offset <= 1);
    }

    private void RestoreAnswerScroll((double Offset, bool AtEnd)? position, bool first, bool streaming)
    {
        if (PrepareAnswerScroller() is not { } scroller || position is not { } before)
        {
            return;
        }

        if (first ? streaming : before.AtEnd)
        {
            scroller.ScrollToEnd();
        }
        else if (!first)
        {
            scroller.ScrollToVerticalOffset(before.Offset);
        }
    }

    private void ResetAnswerScrolling()
    {
        if (_answerScroller is not { } scroller)
        {
            return;
        }

        SmoothScroll.EndPanScroll(scroller);
        SmoothScroll.Cancel(scroller);
        scroller.ScrollToTop();
    }
}

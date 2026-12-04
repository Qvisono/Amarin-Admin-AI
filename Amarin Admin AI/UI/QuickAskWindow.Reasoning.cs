using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.TextFormatting;
using Amarin.Core;

namespace Amarin.UI;

public partial class QuickAskWindow
{
    private const int VisibleReasoningLines = 5;
    private const double ReasoningLineHeight = 19;

    private readonly Queue<string> _waitingReasoningLines = new();
    private TextFormatter? _reasoningFormatter;
    private ReasoningPreview? _observedReasoning;
    private int _reasoningReadThrough;
    private int _reasoningAnimation;
    private bool _dismissingReasoning;
    private bool _reasoningSliding;

    private void RefreshReasoning(ReasoningPreview? preview)
    {
        if (preview is not null && !ReferenceEquals(preview, _observedReasoning))
        {
            if (_dismissingReasoning)
            {
                ClearReasoningView();
            }

            _observedReasoning = preview;
            ReadCompleteReasoningLines(preview);
        }

        if (!_dismissingReasoning)
        {
            PlayReasoningLine();
            SetPendingDots(ReasoningRows.Children.Count == 0);
        }
    }

    private void ReadCompleteReasoningLines(ReasoningPreview preview)
    {
        var start = Math.Max(0, _reasoningReadThrough - preview.Start);
        if (start >= preview.Text.Length)
        {
            return;
        }

        if (_reasoningFormatter is null)
        {
            _reasoningFormatter = TextFormatter.Create(TextOptions.GetTextFormattingMode(ReasoningRows));
            Closed += (_, _) => _reasoningFormatter.Dispose();
        }

        var width = Math.Max(1, Width / _scale - Root.Margin.Left - Root.Margin.Right - 34);
        ReasoningRows.Width = width;
        var properties = new ReasoningRunProperties(ReasoningRows)
        {
            PixelsPerDip = VisualTreeHelper.GetDpi(ReasoningRows).PixelsPerDip
        };
        var paragraph = new ReasoningParagraphProperties(properties, ReasoningRows.FlowDirection);
        var source = new ReasoningTextSource(preview.Text, properties);
        TextLineBreak? previousBreak = null;
        try
        {
            while (start < preview.Text.Length)
            {
                using var line = _reasoningFormatter.FormatLine(source, start, width, paragraph, previousBreak);
                var end = start + line.Length;
                // В конце снимка форматтер добавляет виртуальный конец абзаца. Эта строка
                // продолжает набираться, пока не встретится настоящий перевод или перенос.
                if (end <= start || end > preview.Text.Length)
                {
                    break;
                }

                var text = preview.Text.AsSpan(start, line.Length).Trim();
                if (!text.IsEmpty)
                {
                    if (_waitingReasoningLines.Count == VisibleReasoningLines)
                    {
                        _waitingReasoningLines.Dequeue();
                    }

                    _waitingReasoningLines.Enqueue(text.ToString());
                }

                start = end;
                _reasoningReadThrough = preview.Start + start;
                previousBreak?.Dispose();
                previousBreak = line.GetTextLineBreak();
            }
        }
        finally
        {
            previousBreak?.Dispose();
        }
    }

    private void PlayReasoningLine()
    {
        if (_reasoningSliding || _dismissingReasoning || _waitingReasoningLines.Count == 0)
        {
            return;
        }

        if (!UiMotion.Enabled || !IsVisible)
        {
            while (_waitingReasoningLines.TryDequeue(out var next))
            {
                AddReasoningRow(next);
                TrimReasoningRows();
            }

            return;
        }

        var row = AddReasoningRow(_waitingReasoningLines.Dequeue());
        var slides = ReasoningRows.Children.Count > VisibleReasoningLines;
        var milliseconds = Math.Max(80, 155 - 15 * _waitingReasoningLines.Count);
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var animation = new DoubleAnimation(slides ? ReasoningLineHeight : 0, slides ? 0 : 1, duration)
        {
            DecelerationRatio = 0.65
        };
        _reasoningSliding = true;
        var generation = _reasoningAnimation;
        animation.Completed += (_, _) =>
        {
            if (generation != _reasoningAnimation)
            {
                return;
            }

            if (slides)
            {
                // После снятия сдвига прежняя верхняя строка уже скрыта за краем.
                ReasoningShift.Y = 0;
                ReasoningShift.BeginAnimation(TranslateTransform.YProperty, null);
                TrimReasoningRows();
            }
            else
            {
                row.Opacity = 1;
                row.BeginAnimation(OpacityProperty, null);
            }

            _reasoningSliding = false;
            PlayReasoningLine();
        };

        // Новые порции дополняют очередь, поэтому следующий опрос не перезапускает переход.
        if (slides)
        {
            ReasoningShift.Y = ReasoningLineHeight;
            ReasoningShift.BeginAnimation(TranslateTransform.YProperty, animation);
        }
        else
        {
            row.Opacity = 0;
            row.BeginAnimation(OpacityProperty, animation);
        }
    }

    private TextBlock AddReasoningRow(string text)
    {
        var row = new TextBlock { Text = text, Height = ReasoningLineHeight, VerticalAlignment = VerticalAlignment.Center };
        ReasoningRows.Children.Add(row);
        ReasoningViewport.Height = Math.Min(ReasoningRows.Children.Count, VisibleReasoningLines) * ReasoningLineHeight;
        ReasoningViewport.Visibility = Visibility.Visible;
        return row;
    }

    private void TrimReasoningRows()
    {
        if (ReasoningRows.Children.Count > VisibleReasoningLines)
        {
            ReasoningRows.Children.RemoveAt(0);
        }
    }

    private void DismissReasoning(bool replacedByAnswer = false)
    {
        SetPendingDots(false);
        _waitingReasoningLines.Clear();
        if (ReasoningViewport.Visibility == Visibility.Collapsed)
        {
            return;
        }

        // У ответа и размышления общая область. Первый текст должен быть читаем сразу.
        if (replacedByAnswer || !UiMotion.Enabled || !ReasoningViewport.IsVisible)
        {
            ClearReasoningView();
            return;
        }

        if (_dismissingReasoning)
        {
            return;
        }

        // Сам ответ показывается сразу. Невыведенные строки больше не догоняют поток.
        _dismissingReasoning = true;
        var generation = ++_reasoningAnimation;
        var animation = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(100)) { DecelerationRatio = 0.6 };
        animation.Completed += (_, _) =>
        {
            if (generation == _reasoningAnimation)
            {
                ClearReasoningView();
            }
        };
        ReasoningViewport.BeginAnimation(OpacityProperty, animation);
    }

    private void ClearReasoning()
    {
        _observedReasoning = null;
        _reasoningReadThrough = 0;
        ClearReasoningView();
        SetPendingDots(false);
    }

    private void ClearReasoningView()
    {
        _reasoningAnimation++;
        _dismissingReasoning = false;
        _reasoningSliding = false;
        _waitingReasoningLines.Clear();
        ReasoningViewport.Visibility = Visibility.Collapsed;
        ReasoningViewport.Height = 0;
        ReasoningViewport.BeginAnimation(OpacityProperty, null);
        ReasoningShift.Y = 0;
        ReasoningShift.BeginAnimation(TranslateTransform.YProperty, null);
        ReasoningRows.Children.Clear();
    }

    private void SetPendingDots(bool shown)
    {
        PendingDots.Active = shown;
        PendingDots.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
    }

    // Используем разбиение WPF с той же шириной и шрифтом, что и у видимых строк.
    private sealed class ReasoningTextSource(string text, ReasoningRunProperties properties) : TextSource
    {
        public override TextRun GetTextRun(int index) => index < text.Length
            ? new TextCharacters(text, index, text.Length - index, properties)
            : new TextEndOfParagraph(1);

        public override TextSpan<CultureSpecificCharacterBufferRange> GetPrecedingText(int index)
        {
            var length = Math.Min(index, text.Length);
            return new TextSpan<CultureSpecificCharacterBufferRange>(length,
                new CultureSpecificCharacterBufferRange(properties.CultureInfo, new CharacterBufferRange(text, 0, length)));
        }

        public override int GetTextEffectCharacterIndexFromTextSourceCharacterIndex(int index) => index;
    }

    private sealed class ReasoningParagraphProperties(ReasoningRunProperties properties, FlowDirection direction) : TextParagraphProperties
    {
        public override TextRunProperties DefaultTextRunProperties => properties;
        public override FlowDirection FlowDirection => direction;
        public override TextAlignment TextAlignment => TextAlignment.Left;
        public override TextWrapping TextWrapping => TextWrapping.Wrap;
        public override double LineHeight => ReasoningLineHeight;
        public override bool FirstLineInParagraph => false;
        public override TextMarkerProperties? TextMarkerProperties => null;
        public override double Indent => 0;
    }

    private sealed class ReasoningRunProperties : TextRunProperties
    {
        public ReasoningRunProperties(FrameworkElement rows)
        {
            Typeface = new Typeface(TextElement.GetFontFamily(rows), TextElement.GetFontStyle(rows),
                TextElement.GetFontWeight(rows), TextElement.GetFontStretch(rows));
            FontRenderingEmSize = TextElement.GetFontSize(rows);
            CultureInfo = rows.Language.GetEquivalentCulture();
            PixelsPerDip = VisualTreeHelper.GetDpi(rows).PixelsPerDip;
        }

        public override Typeface Typeface { get; }
        public override double FontRenderingEmSize { get; }
        public override double FontHintingEmSize => FontRenderingEmSize;
        public override CultureInfo CultureInfo { get; }
        public override Brush ForegroundBrush => Brushes.Transparent;
        public override Brush? BackgroundBrush => null;
        public override TextDecorationCollection? TextDecorations => null;
        public override TextEffectCollection? TextEffects => null;
    }
}

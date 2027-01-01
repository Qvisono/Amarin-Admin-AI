using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Amarin.Core;

namespace Amarin.UI;

internal sealed partial class AssistantMessageView
{
    private readonly HashSet<ReasoningTranscript> _openThoughts = [];
    private Expander? _thought;
    private ReasoningTranscript? _currentReasoning;
    private bool _thinking;
    private TimeSpan _thinkingDuration;

    internal Expander? ReasoningSection => _thought;

    // Ответ может прийти до первого тика интерфейса. Текст берём с самого сообщения,
    // поэтому прочитать его можно и после завершения, и после перестройки ленты.
    internal bool RefreshReasoning()
    {
        var reasoning = _toolsSource?.Reasoning;
        var changed = _currentReasoning != reasoning;
        if (changed)
        {
            var column = (StackPanel)Body.Parent;
            if (_thought is not null) { column.Children.Remove(_thought); }
            _currentReasoning = reasoning;
            _thought = null;
            if (reasoning is null) { return true; }

            _thought = ReasoningFold(reasoning, TimeSpan.Zero);
            column.Children.Insert(column.Children.IndexOf(Body), _thought);
            if (column.IsVisible) { UiMotion.Enter(_thought, dy: 3, milliseconds: 160); }
        }
        if (_thought is null || reasoning is null || _toolsSource is null) { return false; }

        var live = _toolsSource.Status == AssistantStatus.Streaming && _toolsSource.Text.Length == 0;
        var duration = _toolsSource.ThinkingDuration;
        if (changed || _thinking != live || _thinkingDuration != duration)
        {
            _thinking = live;
            _thinkingDuration = duration;
            var label = ThoughtLabel(duration, live);
            _thought.Header = label;
            AutomationProperties.SetName(_thought, label.Text);
        }
        if (_thought.IsExpanded && _thought.Content is ThoughtText text)
        {
            changed |= text.Append(reasoning, live);
        }
        return changed;
    }

    private static TextBlock ThoughtLabel(TimeSpan duration, bool live)
    {
        var label = new TextBlock
        {
            Text = !live && duration.TotalSeconds >= .5
                ? Loc.Format("S.Step.Thought", ChatFormat.Duration(duration))
                : Loc.Get("S.Step.Live"),
            FontSize = StepFontSize,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, live ? "Text.Tertiary" : "Text.Muted");
        if (live) { StepReveal.Shimmer(label); }
        return label;
    }

    private Expander ReasoningFold(ReasoningTranscript reasoning, TimeSpan duration)
    {
        var label = ThoughtLabel(duration, false);
        var fold = new Expander
        {
            Tag = reasoning,
            Header = label,
            Style = (Style)Host.FindResource("StepExpander")
        };
        AutomationProperties.SetName(fold, label.Text);
        fold.Expanded += (_, e) =>
        {
            if (e.OriginalSource != fold) { return; }
            _openThoughts.Add(reasoning);
            var text = (ThoughtText)(fold.Content ??= new ThoughtText());
            text.Append(reasoning, fold == _thought && _thinking);
        };
        fold.Collapsed += (_, e) =>
        {
            if (e.OriginalSource == fold) { _openThoughts.Remove(reasoning); }
        };
        fold.IsExpanded = _openThoughts.Contains(reasoning);
        return fold;
    }

    private sealed class ThoughtText : RichTextBox
    {
        private readonly Paragraph _paragraph = new() { Margin = new Thickness(0) };
        private int _through;

        public ThoughtText()
        {
            IsReadOnly = true;
            IsUndoEnabled = false;
            BorderThickness = new Thickness(0);
            Background = Brushes.Transparent;
            Padding = new Thickness(0);
            FontSize = Math.Max(12.5, ChatFonts.BodySize - 1);
            Document.PagePadding = new Thickness(0);
            Document.LineHeight = Math.Max(18, ChatFonts.AssistantLine - 1);
            Document.Blocks.Clear();
            Document.Blocks.Add(_paragraph);
            MaxHeight = 12 * Document.LineHeight;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            SetResourceReference(ForegroundProperty, "Text.Secondary");
            SetResourceReference(SelectionBrushProperty, "Bg.Elevated");
        }

        public bool Append(ReasoningTranscript reasoning, bool live)
        {
            var part = reasoning.ReadFrom(_through);
            if (part.Length == 0) { return false; }

            // При чтении начала длинного рассуждения новая дельта не должна возвращать к концу.
            var follow = live && Selection.IsEmpty && VerticalOffset + ViewportHeight >= ExtentHeight - 2;
            var run = new Run(part);
            if (_through > 0 && live && IsVisible && UiMotion.Enabled && Foreground is SolidColorBrush brush)
            {
                var color = brush.CloneCurrentValue();
                color.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(.1, 1, TimeSpan.FromMilliseconds(210))
                {
                    DecelerationRatio = .85, FillBehavior = FillBehavior.Stop
                });
                run.Foreground = color;
            }
            _paragraph.Inlines.Add(run);
            _through += part.Length;
            if (follow)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    if (IsVisible && Selection.IsEmpty) { ScrollToEnd(); }
                }, DispatcherPriority.Loaded);
            }
            return true;
        }
    }
}

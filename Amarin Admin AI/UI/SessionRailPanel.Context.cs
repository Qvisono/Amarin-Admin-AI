using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Amarin.Core;

namespace Amarin.UI;

public partial class SessionRailPanel
{
    internal event Action<ContextBucket?>? InspectRequested;
    internal event Action? ExportRequested;
    internal event EventHandler? CloseRequested;
    internal ContextInspection? Inspection => _snapshot.Context?.Inspection;
    private enum GraphMode { Added, Total, Cache }
    private GraphMode _mode;
    private readonly List<Button> _categoryButtons = [];

    private void LinkCategory(FrameworkElement element, SessionRailContextCategory category)
    {
        element.Tag = category;
        element.MouseEnter += (_, _) => HighlightCategory(category);
        element.MouseLeave += (_, _) => HighlightCategory(null);
    }

    private void HighlightCategory(SessionRailContextCategory? category)
    {
        foreach (var button in _categoryButtons)
        {
            button.Opacity = category is null || Equals(button.Tag, category) ? 1 : .55;
        }
        foreach (FrameworkElement bar in HistoryBars.Children)
        {
            bar.Opacity = category is null || bar.Tag is null || Equals(bar.Tag, category) ? 1 : .3;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
    private void Raw_Click(object sender, RoutedEventArgs e) => InspectRequested?.Invoke(null);
    private void Export_Click(object sender, RoutedEventArgs e) => ExportRequested?.Invoke();
    internal void BackToOverview() => ShowCompact(false);

    internal static SessionRailContextCategory Category(ContextBucket bucket) => bucket switch
    {
        ContextBucket.Messages => SessionRailContextCategory.Conversation,
        ContextBucket.Files => SessionRailContextCategory.Files,
        ContextBucket.Tools => SessionRailContextCategory.Tools,
        ContextBucket.Agents => SessionRailContextCategory.Agents,
        ContextBucket.Shell => SessionRailContextCategory.Shell,
        ContextBucket.Catalog => SessionRailContextCategory.Catalog,
        ContextBucket.Summary => SessionRailContextCategory.Summary,
        _ => SessionRailContextCategory.System
    };

    internal static string ColorKey(SessionRailContextCategory category) => category switch
    {
        SessionRailContextCategory.Files => "Code.Keyword",
        SessionRailContextCategory.Conversation => "Text.Tertiary",
        SessionRailContextCategory.Tools => "Code.Function",
        SessionRailContextCategory.Agents => "Code.Control",
        SessionRailContextCategory.Shell => "Status.Success",
        SessionRailContextCategory.Catalog => "Code.Type",
        SessionRailContextCategory.Summary => "Code.Number",
        _ => "Text.Muted"
    };

    internal static string ContextPartLabel(SessionRailContextCategory category) =>
        Loc.Get(category switch
        {
            SessionRailContextCategory.Conversation => "S.Inspect.Messages",
            SessionRailContextCategory.Tools => "S.Cost.Tools",
            SessionRailContextCategory.Files => "S.SessionRail.Files",
            SessionRailContextCategory.System => "S.SessionRail.ContextSystem",
            SessionRailContextCategory.Agents => "S.Cost.Agents",
            SessionRailContextCategory.Shell => "S.Inspect.Shell",
            SessionRailContextCategory.Catalog => "S.Inspect.Catalog",
            SessionRailContextCategory.Summary => "S.Inspect.Summary",
            _ => throw new ArgumentOutOfRangeException(nameof(category))
        });

    private static string CountLabel(long value) => value < 1000 ? value.ToString(CultureInfo.CurrentCulture)
        : value < 1_000_000 ? $"{value / 1000d:0.#}k" : $"{value / 1_000_000d:0.##}M";

    private static string Share(double fraction) => fraction.ToString(fraction is > 0 and < .01 ? "P1" : "P0",
        CultureInfo.CurrentCulture);

    private static System.Windows.Shapes.Path CategoryIcon(SessionRailContextCategory category)
    {
        var path = new System.Windows.Shapes.Path
        {
            Width = 13, Height = 13, Stretch = Stretch.Uniform, StrokeThickness = 1.25,
            StrokeLineJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Data = Glyphs.Get(category switch
            {
                SessionRailContextCategory.Conversation => "M1,1 H15 V11 H10 L7,15 V11 H1 Z",
                SessionRailContextCategory.Files => "M3,1 H9 L13,5 V15 H3 Z M9,1 V5 H13",
                SessionRailContextCategory.Shell => "M1,2 H15 V14 H1 Z M4,5 L7,8 L4,11 M8,11 H12",
                SessionRailContextCategory.Catalog => "M1,2 H4 V5 H1 Z M1,10 H4 V13 H1 Z M7,3.5 H15 M7,11.5 H13",
                SessionRailContextCategory.Summary => "M1,2 H15 M1,7 H15 M1,12 H9",
                SessionRailContextCategory.Agents => "M4,1 H12 V9 H4 Z M1,15 V13 L6,9 M15,15 V13 L10,9",
                SessionRailContextCategory.Tools => "M6,2 L1,8 L6,14 M10,2 L15,8 L10,14",
                _ => "M1,4 H9 M12,4 H15 M9,2 H12 V6 H9 Z M1,12 H4 M7,12 H15 M4,10 H7 V14 H4 Z"
            })
        };
        path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, ColorKey(category));
        return path;
    }

    private static Border Tint(string key, double opacity = 1, double radius = 0)
    {
        var face = new Border { Opacity = opacity, CornerRadius = new CornerRadius(radius) };
        face.SetResourceReference(BackgroundProperty, key);
        return face;
    }

    private static void AddColumn(Grid grid, UIElement child, double weight)
    {
        Grid.SetColumn(child, grid.ColumnDefinitions.Count);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
        grid.Children.Add(child);
    }

    private void ShowContext(SessionRailContext? context)
    {
        var hasScale = context is { CapacityTokens: > 0 };
        ContextUnavailable.Visibility = context is null ? Visibility.Visible : Visibility.Collapsed;
        ContextPercent.Visibility = ContextBar.Visibility = hasScale ? Visibility.Visible : Visibility.Collapsed;
        ContextAttachmentNote.Visibility = context?.HasUnmeasuredAttachments == true ? Visibility.Visible : Visibility.Collapsed;
        ExportContextButton.Visibility = RawButton.Visibility = Inspection is null ? Visibility.Collapsed : Visibility.Visible;
        UsedSegments.Children.Clear();
        UsedSegments.ColumnDefinitions.Clear();
        _categoryButtons.Clear();
        ContextMap.Children.Clear();
        ContextMap.ColumnDefinitions.Clear();
        ContextParts.Children.Clear();
        TabRing.Data = hasScale && context!.Fraction > 0
            ? ContextRing.BuildArc(0, Math.Min(359.999, context.Fraction * 360)) : null;
        ContextTotal.Text = ContextCache.Text = ContextPercent.Text = "";
        ContextCache.Visibility = Visibility.Collapsed;
        ShowGraph();
        if (context is null)
        {
            return;
        }

        ContextTotal.Text = (context.IsEstimate ? "≈ " : "") + CountLabel(context.UsedTokens) +
            (hasScale ? " / " + CountLabel(context.CapacityTokens) : "");
        ContextTotal.ToolTip = $"{context.UsedTokens:N0}" + (hasScale ? $" / {context.CapacityTokens:N0}" : "");
        ContextPercent.Text = $"{context.Fraction * 100:0}%";
        ContextUsedColumn.Width = new GridLength(Math.Min(context.UsedTokens, context.CapacityTokens), GridUnitType.Star);
        ContextFreeColumn.Width = new GridLength(Math.Max(0, context.CapacityTokens - context.UsedTokens), GridUnitType.Star);

        if (Inspection?.Samples is { Count: > 0 } samples && samples[^1] is { Cached: { } cached, Tokens: > 0 } last)
        {
            ContextCache.Visibility = Visibility.Visible;
            var hit = $"{100d * cached / last.Tokens:0.##}%";
            ContextCache.Text = "·  " + Loc.Format("S.Inspect.CacheRate", hit);
            ContextCache.ToolTip = Loc.Format("S.Inspect.Hit", hit, CountLabel(cached));
        }

        var parts = context.Parts.Where(p => p.Tokens > 0).ToArray();
        var total = Math.Max(1, parts.Sum(p => p.Tokens));
        // Крупные категории занимают свою долю. Мелкие делят одну колонку по вертикали.
        var large = parts.TakeWhile(p => (double)p.Tokens / total >= .10).Take(3).ToArray();
        foreach (var part in parts)
        {
            var segment = Tint(ColorKey(part.Category), 1, 1);
            segment.Margin = new Thickness(0, 0, .6, 0);
            AddColumn(UsedSegments, segment, part.Tokens);
        }
        foreach (var part in large)
        {
            AddColumn(ContextMap, Tile(part, total, true), part.Tokens);
        }

        var rest = parts.Skip(large.Length).ToArray();
        if (rest.Length > 0)
        {
            var stack = new System.Windows.Controls.Primitives.UniformGrid { Columns = rest.Length > 3 ? 2 : 1 };
            foreach (var part in rest)
            {
                stack.Children.Add(Tile(part, total, false));
            }
            AddColumn(ContextMap, stack, Math.Max(total * (rest.Length > 3 ? .17 : .11), rest.Sum(p => p.Tokens)));
        }

        foreach (var setup in new[] { false, true })
        {
            var rows = parts.Where(p => (p.Category is SessionRailContextCategory.System or
                SessionRailContextCategory.Catalog or SessionRailContextCategory.Summary) == setup).ToArray();
            if (rows.Length == 0)
            {
                continue;
            }

            var heading = new DockPanel { Margin = new Thickness(0, 10, 0, 7) };
            var sum = Meta(CountLabel(rows.Sum(p => p.Tokens)));
            sum.FontSize = 13;
            DockPanel.SetDock(sum, Dock.Right);
            heading.Children.Add(sum);
            heading.Children.Add(Text(Loc.Get(setup ? "S.Inspect.Setup" : "S.Inspect.Session"), "ContextHeading"));
            ContextParts.Children.Add(heading);
            var table = new StackPanel();
            var outline = new Border
            {
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Child = table
            };
            outline.SetResourceReference(Border.BorderBrushProperty, "Border.Default");
            ContextParts.Children.Add(outline);
            foreach (var part in rows)
            {
                if (table.Children.Count != 0)
                {
                    var separator = Tint("Border.Subtle");
                    separator.Height = 1;
                    table.Children.Add(separator);
                }
                table.Children.Add(ContextPartRow(part, total));
            }
        }
    }

    private Button PartButton(SessionRailContextPart part, long total)
    {
        var label = ContextPartLabel(part.Category);
        var button = new Button
        {
            Style = (Style)FindResource("RailActionRow"), Margin = new Thickness(0),
            ToolTip = $"{label} · ≈ {part.Tokens:N0} · {Share((double)part.Tokens / total)}",
            Focusable = true
        };
        LinkCategory(button, part.Category);
        _categoryButtons.Add(button);
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        button.Click += (_, _) => InspectRequested?.Invoke(Enum.GetValues<ContextBucket>().First(b => Category(b) == part.Category));
        return button;
    }

    private Button Tile(SessionRailContextPart part, long total, bool large)
    {
        var button = PartButton(part, total);
        button.Height = double.NaN;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        button.Margin = new Thickness(1);
        var key = ColorKey(part.Category);
        var tile = new Grid { Margin = new Thickness(-6, 0, -6, 0) };
        var tint = Tint(key, .27, 5);
        tint.OpacityMask = new LinearGradientBrush(Colors.Black, Color.FromArgb(150, 0, 0, 0), 90);
        tile.Children.Add(tint);
        var outline = new Border { CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), Opacity = .17 };
        outline.SetResourceReference(Border.BorderBrushProperty, key);
        tile.Children.Add(outline);
        var icon = CategoryIcon(part.Category);
        tile.Children.Add(icon);
        if (large)
        {
            icon.HorizontalAlignment = HorizontalAlignment.Left;
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.Margin = new Thickness(8, 9, 0, 0);
            var text = Meta(ContextPartLabel(part.Category));
            text.VerticalAlignment = VerticalAlignment.Top;
            text.Margin = new Thickness(27, 7, 4, 0);
            text.SetResourceReference(ForegroundProperty, "Text.Secondary");
            tile.Children.Add(text);
            var stats = new StackPanel
            {
                Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 6), VerticalAlignment = VerticalAlignment.Bottom
            };
            var share = Text($"{100d * part.Tokens / total:0}%", "RailTitle");
            share.FontSize = 16;
            var count = Meta(CountLabel(part.Tokens));
            count.Margin = new Thickness(6, 2, 0, 0);
            stats.Children.Add(share);
            stats.Children.Add(count);
            tile.Children.Add(stats);
            tile.SizeChanged += (_, e) =>
            {
                var width = e.NewSize.Width;
                text.Visibility = width >= 122 ? Visibility.Visible : Visibility.Collapsed;
                stats.Visibility = width >= 43 ? Visibility.Visible : Visibility.Collapsed;
                count.Visibility = width >= 114 ? Visibility.Visible : Visibility.Collapsed;
                share.FontSize = width >= 95 ? 17 : 14;
            };
        }
        button.Content = tile;
        return button;
    }

    private Button ContextPartRow(SessionRailContextPart part, long total)
    {
        var button = PartButton(part, total);
        button.Height = 32;
        var row = new Grid { Margin = new Thickness(6, 0, 6, 0) };
        var key = ColorKey(part.Category);
        var fraction = (double)part.Tokens / total;
        var name = Text(ContextPartLabel(part.Category), "RailText");
        name.Margin = new Thickness(23, 0, 5, 0);
        name.FontSize = 13.5;
        name.FontWeight = FontWeights.SemiBold;
        name.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        AddColumn(row, name, 6.1);
        var dot = CategoryIcon(part.Category);
        dot.HorizontalAlignment = HorizontalAlignment.Left;
        row.Children.Add(dot);
        var gauge = new Grid { Height = 3 };
        gauge.Children.Add(Tint("Bg.Track", 1, 1));
        var fill = Tint(key, 1, 1);
        fill.RenderTransform = new ScaleTransform(fraction, 1);
        gauge.Children.Add(fill);
        AddColumn(row, gauge, 2.8);
        var amount = Text(CountLabel(part.Tokens), "RailText");
        amount.HorizontalAlignment = HorizontalAlignment.Right;
        amount.FontSize = 13.5;
        amount.FontWeight = FontWeights.SemiBold;
        amount.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        AddColumn(row, amount, 1.65);
        var share = Meta(Share(fraction));
        share.HorizontalAlignment = HorizontalAlignment.Right;
        share.FontSize = 12.5;
        AddColumn(row, share, 1.6);
        button.Content = row;
        return button;
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        _mode = sender == TotalMode ? GraphMode.Total : sender == CacheTab ? GraphMode.Cache : GraphMode.Added;
        ShowGraph(animate: true);
    }

    private void ShowGraph(bool animate = false)
    {
        HistoryBars.Children.Clear();
        HistoryPanel.Visibility = Visibility.Collapsed;
        if (Inspection is not { } data)
        {
            return;
        }

        // Старые переписки не содержат показаний по запросам. Для них строим
        // приближённый график по сохранившимся частям текущего окна.
        var estimated = data.Samples.Count == 0;
        var samples = data.Samples;
        var estimatedBuckets = new List<ContextBucket>();
        if (estimated)
        {
            var sum = 0;
            var history = new List<PromptSample>();
            foreach (var step in data.Items.GroupBy(i => i.Step))
            {
                history.Add(new PromptSample(sum += step.Sum(i => i.Tokens), null));
                estimatedBuckets.Add(step.GroupBy(i => i.Bucket).MaxBy(g => g.Sum(i => i.Tokens))!.Key);
            }
            samples = history;
        }
        if (samples.Count == 0)
        {
            return;
        }

        HistoryPanel.Visibility = Visibility.Visible;
        GraphTitle.Text = Loc.Get(estimated ? "S.Inspect.Estimated" : _mode switch
        {
            GraphMode.Cache => "S.Inspect.CacheOverTime",
            GraphMode.Total => "S.Inspect.TotalOverTime",
            _ => "S.Inspect.AddedOverTime"
        });
        CacheTab.Visibility = samples.Any(sample => sample.Cached.HasValue) ? Visibility.Visible : Visibility.Collapsed;
        if (_mode == GraphMode.Cache && CacheTab.Visibility == Visibility.Collapsed)
        {
            _mode = GraphMode.Added;
        }
        foreach (var (button, mode) in new[] { (AddedMode, GraphMode.Added), (TotalMode, GraphMode.Total), (CacheTab, GraphMode.Cache) })
        {
            button.FontWeight = _mode == mode ? FontWeights.SemiBold : FontWeights.Normal;
            button.FontSize = 12.5;
            button.Padding = new Thickness(6, 3, 5, 3);
            button.SetResourceReference(ForegroundProperty, _mode == mode ? "Text.Primary" : "Text.Muted");
        }

        var start = Math.Max(0, samples.Count - 60);
        var values = Enumerable.Range(start, samples.Count - start).Select(i => _mode switch
        {
            GraphMode.Total => samples[i].Tokens,
            GraphMode.Cache => samples[i].Cached,
            _ => samples[i].Tokens - (i == 0 ? 0 : samples[i - 1].Tokens)
        }).ToArray();
        var peak = Math.Max(1, values.Max(v => Math.Abs((long)v.GetValueOrDefault())));
        HistoryBars.Columns = Math.Max(12, values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var source = samples[start + i].SourceTool;
            var category = Category(estimated ? estimatedBuckets[start + i] :
                source is null ? ContextBucket.Messages : ContextInspection.BucketFor(source));
            var key = value is null ? "Text.Faint" : value < 0 ? "Code.Number" :
                _mode == GraphMode.Cache ? "Status.Success" : _mode == GraphMode.Total ? "Code.Type" : ColorKey(category);
            var bar = Tint(key, .86, 1);
            bar.Height = Math.Max(2, 48d * Math.Abs((long)value.GetValueOrDefault()) / peak);
            bar.VerticalAlignment = VerticalAlignment.Bottom;
            bar.Margin = new Thickness(1, 0, 1, 0);
            var hit = new Grid { Background = Brushes.Transparent, ToolTip = $"#{start + i + 1} · {value?.ToString("N0", CultureInfo.CurrentCulture) ?? "?"}" };
            if (_mode == GraphMode.Added && value >= 0)
            {
                LinkCategory(hit, category);
                hit.ToolTip += " · " + (source ?? ContextPartLabel(category));
            }
            ToolTipService.SetInitialShowDelay(hit, 50);
            if (animate && UiMotion.Enabled && IsVisible)
            {
                var grow = new ScaleTransform();
                bar.RenderTransformOrigin = new Point(.5, 1);
                bar.RenderTransform = grow;
                grow.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.08, 1, TimeSpan.FromMilliseconds(240))
                {
                    DecelerationRatio = .9, FillBehavior = FillBehavior.Stop
                });
            }
            hit.Children.Add(bar);
            HistoryBars.Children.Add(hit);
        }
        GraphStart.Text = $"#{start + 1} · {Label(values[0])}";
        GraphPeak.Text = Loc.Format("S.Inspect.Peak", (_mode == GraphMode.Added ? "+" : "") + CountLabel(peak));
        GraphEnd.Text = values.Length > 1 ? $"#{samples.Count} · {CountLabel(samples[^1].Tokens)}" : "";

        static string Label(int? value) => value.HasValue ? CountLabel(value.Value) : "?";
    }
}

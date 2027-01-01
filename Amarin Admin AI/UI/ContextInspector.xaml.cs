using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Amarin.Core;

namespace Amarin.UI;

/// <summary>Фиксированный снимок. Новый шаг в чате не меняет текст под выделением.</summary>
public partial class ContextInspector : UserControl
{
    private sealed record Entry(ContextItem Item, string Title, Brush Color)
    {
        public string Count => Item.Tokens.ToString("N0", CultureInfo.CurrentCulture);
    }

    private readonly Entry[] _all;
    private readonly ContextBucket? _bucket;
    private Entry[] _visible = [];
    private double[] _ends = [];
    internal event Action? CloseRequested;

    internal ContextInspector(ContextInspection inspection, ContextBucket? bucket)
    {
        InitializeComponent();
        _bucket = bucket;
        _all = inspection.Items.Select(item => new Entry(item, TitleFor(item),
            (Brush)FindResource(SessionRailPanel.ColorKey(SessionRailPanel.Category(item.Bucket))))).ToArray();
        if (bucket.HasValue)
        {
            CategoryTab.Content = SessionRailPanel.ContextPartLabel(SessionRailPanel.Category(bucket.Value));
            CategoryTab.Visibility = Visibility.Visible;
        }
        Filter(bucket.HasValue ? CategoryTab : AllTab);
        UiMotion.Enter(Card, dy: 8);
    }

    internal void FocusFirst() => Parts.Focus();

    private static string TitleFor(ContextItem item)
    {
        var prefix = item.Label switch
        {
            "user" => Loc.Get("S.Inspect.User"),
            "assistant" => Loc.Get("S.Inspect.Assistant"),
            _ => item.Label
        };
        if (item.Section == ContextSection.Tools)
        {
            return prefix;
        }
        var preview = item.Text[..Math.Min(item.Text.Length, 90)].ReplaceLineEndings(" ").Trim();
        return prefix.Length == 0 ? preview : $"{prefix}  {preview}";
    }

    private void Tab_Click(object sender, RoutedEventArgs e) => Filter((Button)sender);

    private void Filter(Button tab)
    {
        foreach (Button button in Tabs.Children)
        {
            button.SetResourceReference(BackgroundProperty, button == tab ? "Bg.Selected" : "Bg.Sheet");
            button.SetResourceReference(ForegroundProperty, button == tab ? "Text.Primary" : "Text.Muted");
        }
        var previous = Parts.SelectedItem as Entry;
        _visible = _all.Where(entry => tab == AllTab || tab == CategoryTab && entry.Item.Bucket == _bucket ||
            tab == SystemTab && entry.Item.Section == ContextSection.System ||
            tab == ToolsTab && entry.Item.Section == ContextSection.Tools ||
            tab == MessagesTab && entry.Item.Section == ContextSection.Messages).ToArray();
        var sum = _visible.Sum(row => (long)Math.Max(1, row.Item.Tokens));
        var end = 0d;
        _ends = _visible.Select(row => end += Math.Max(1, row.Item.Tokens) / (double)sum).ToArray();
        Total.Text = Loc.Format("S.Inspect.Parts", _visible.Length, _visible.Sum(row => row.Item.Tokens).ToString("N0", CultureInfo.CurrentCulture));
        Parts.ItemsSource = _visible;
        DrawStrip();
        SelectItem(previous is null ? 0 : Math.Max(0, Array.IndexOf(_visible, previous)));
        UpdatePreview();
    }

    // Длинная переписка даёт тысячи частей. Одна картинка вместо тысяч элементов раскладки.
    private void DrawStrip()
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            var start = 0d;
            for (var i = 0; i < _ends.Length; i++)
            {
                dc.DrawRectangle(_visible[i].Color, null, new Rect(start, 0, _ends[i] - start, 1));
                start = _ends[i];
            }
        }
        StripImage.Source = new DrawingImage(drawing);
    }

    private void Part_Changed(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        var index = Parts.SelectedIndex;
        Previous.IsEnabled = index > 0;
        Next.IsEnabled = index >= 0 && index < _visible.Length - 1;
        Copy.IsEnabled = index >= 0;
        Copy.Content = Loc.Get("S.Common.Copy");
        ShowPosition(index);
        if (Parts.SelectedItem is not Entry row)
        {
            PartTitle.Text = Loc.Get("S.Inspect.Empty");
            PartMeta.Text = Body.Text = "";
            return;
        }

        PartTitle.Text = row.Title;
        var category = SessionRailPanel.ContextPartLabel(SessionRailPanel.Category(row.Item.Bucket));
        PartMeta.Text = $"{category}  ·  {index + 1} / {_visible.Length}  ·  ≈ {row.Count}";
        Body.Text = row.Item.Text.Length == 0 ? Loc.Get("S.SessionRail.AttachmentsUnknown") : row.Item.Text;
        Body.ScrollToHome();
    }

    private void ShowPosition(int index)
    {
        if (index < 0 || index >= _ends.Length)
        {
            Marker.Visibility = Visibility.Collapsed;
            PartHint.Text = "";
            return;
        }

        var start = index == 0 ? 0 : _ends[index - 1];
        Marker.Visibility = Visibility.Visible;
        Marker.Width = Math.Max(3, (_ends[index] - start) * Strip.ActualWidth);
        Marker.Margin = new Thickness(Math.Min(start * Strip.ActualWidth, Math.Max(0, Strip.ActualWidth - Marker.Width)), 0, 0, 0);
        PartHint.Text = $"{start:P0}  ·  {_visible[index].Title}  ·  ≈ {_visible[index].Count}";
    }

    private int Hit(MouseEventArgs e)
    {
        var index = Array.BinarySearch(_ends, e.GetPosition(Strip).X / Math.Max(1, Strip.ActualWidth));
        return Math.Min(_ends.Length - 1, index < 0 ? ~index : index);
    }

    private void Strip_Move(object sender, MouseEventArgs e) => ShowPosition(Hit(e));
    private void Strip_Leave(object sender, MouseEventArgs e) => ShowPosition(Parts.SelectedIndex);
    private void Strip_SizeChanged(object sender, SizeChangedEventArgs e) => ShowPosition(Parts.SelectedIndex);

    private void Strip_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SelectItem(Hit(e));
    }

    private void SelectItem(int index)
    {
        if (index >= 0 && index < _visible.Length)
        {
            Parts.SelectedIndex = index;
            Parts.ScrollIntoView(_visible[index]);
        }
    }

    private void Move_Click(object sender, RoutedEventArgs e) =>
        SelectItem(Parts.SelectedIndex + (sender == Next ? 1 : -1));

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Parts.SelectedItem is Entry row)
        {
            Copy.Content = Loc.Get(ClipboardWrite.Try(() => Clipboard.SetText(row.Item.Text))
                ? "S.Common.Copied" : "S.SavedFile.CopyFailedTitle");
        }
    }

    private void Outside_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseRequested?.Invoke();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}

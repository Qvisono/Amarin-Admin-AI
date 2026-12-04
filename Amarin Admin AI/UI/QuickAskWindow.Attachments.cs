using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Amarin.Core;
using Amarin.Tools;
using Shape = System.Windows.Shapes.Shape;
using ShapePath = System.Windows.Shapes.Path;

namespace Amarin.UI;

public partial class QuickAskWindow
{
    private readonly List<ImageAttachment> _quickImages = [];
    private readonly List<FileAttachment> _quickFiles = [];
    private readonly List<string> _quickAttachmentNotes = [];

    internal Func<string?>? ImageModelWarning { get; set; }

    private void Attach_Click(object sender, RoutedEventArgs e)
    {
        var picker = ComposerAttachments.FilePicker();
        if (picker.ShowDialog(this) == true)
        {
            AddQuickFiles(picker.FileNames);
        }

        Input.Focus();
    }

    private void QuickAsk_DragOver(object sender, DragEventArgs e)
    {
        if (MainWindow.HasDroppableAttachment(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void QuickAsk_Drop(object sender, DragEventArgs e)
    {
        if (TryAttachData(e.Data, Loc.Get("S.Attach.Dropped")))
        {
            e.Handled = true;
            Input.Focus();
        }
    }

    private bool TryPasteQuickAttachment()
    {
        try
        {
            return Clipboard.GetDataObject() is { } data && TryAttachData(data, Loc.Get("S.Attach.Pasted"));
        }
        catch (ExternalException)
        {
            // Если буфер занят, обычная вставка текста остаётся за TextBox.
            return false;
        }
    }

    internal bool TryAttachData(IDataObject data, string imageLabel)
    {
        if (!MainWindow.HasDroppableAttachment(data))
        {
            return false;
        }

        if (data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            AddQuickFiles(paths);
            return true;
        }

        if (!ClipboardImages.Contains(data))
        {
            return false;
        }

        _quickAttachmentNotes.Clear();
        ComposerAttachments.AddImage(ClipboardImages.TryRead(data, imageLabel), _quickImages, NoteQuickAttachment);
        RefreshQuickAttachments();
        return true;
    }

    private void AddQuickFiles(IEnumerable<string> paths)
    {
        _quickAttachmentNotes.Clear();
        var previousFiles = _quickFiles.Count;
        ComposerAttachments.AddFiles(paths, _quickImages, _quickFiles, NoteQuickAttachment);
        if (_quickFiles.Count > previousFiles)
        {
            Detached.Run(DocumentDigest.WarmAsync([.. _quickFiles], CancellationToken.None), "quick_ask_digest");
        }

        RefreshQuickAttachments();
    }

    private void NoteQuickAttachment(string text)
    {
        if (!_quickAttachmentNotes.Contains(text))
        {
            _quickAttachmentNotes.Add(text);
        }
    }

    internal void ClearQuickAttachments()
    {
        if (_quickImages.Count == 0 && _quickFiles.Count == 0 && _quickAttachmentNotes.Count == 0)
        {
            return;
        }

        _quickImages.Clear();
        _quickFiles.Clear();
        _quickAttachmentNotes.Clear();
        RefreshQuickAttachments();
    }

    private void RefreshQuickAttachments()
    {
        QuickAttachments.Items.Clear();
        foreach (var image in _quickImages)
        {
            var thumbnail = new Image { Width = 24, Height = 24, Stretch = Stretch.UniformToFill, Source = MainWindow.TryDecode(image) };
            QuickAttachments.Items.Add(QuickAttachmentCard(image.Label ?? Loc.Get("S.Export.Image"), thumbnail, "S.Attach.RemoveImage",
                () => _quickImages.Remove(image)));
        }

        foreach (var file in _quickFiles)
        {
            QuickAttachments.Items.Add(QuickAttachmentCard(file.FileName, null, "S.Attach.RemoveFile",
                () => _quickFiles.Remove(file)));
        }

        var vision = _quickImages.Count > 0 ? ImageModelWarning?.Invoke() : null;
        var notes = vision is null ? _quickAttachmentNotes : _quickAttachmentNotes.Append(vision);
        QuickAttachmentWarning.Text = string.Join(" ", notes);
        QuickAttachmentWarning.Visibility = QuickAttachmentWarning.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        QuickAttachmentsHost.Visibility = QuickAttachments.Items.Count > 0 || QuickAttachmentWarning.Visibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private Border QuickAttachmentCard(string label, Image? thumbnail, string removeKey, Action remove)
    {
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 5, 5),
            Padding = new Thickness(5, 1, 1, 1),
            ToolTip = label
        };
        card.SetResourceReference(Border.BackgroundProperty, "Bg.Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Border.Default");
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        card.Child = row;
        if (thumbnail is not null)
        {
            thumbnail.Margin = new Thickness(0, 0, 5, 0);
            row.Children.Add(thumbnail);
        }

        var name = new TextBlock
        {
            Text = label,
            MaxWidth = 182,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        row.Children.Add(name);

        var cross = new ShapePath
        {
            Data = Geometry.Parse("M0,0 L7,7 M7,0 L0,7"),
            Width = 8,
            Height = 8,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.25,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        cross.SetResourceReference(Shape.StrokeProperty, "Text.Muted");
        var button = new Button
        {
            Width = 24,
            Height = 24,
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = Loc.Get(removeKey),
            Content = cross
        };
        button.SetResourceReference(StyleProperty, "MsgActionButton");
        button.SetResourceReference(FocusVisualStyleProperty, "AppFocusVisual");
        AutomationProperties.SetName(button, Loc.Get(removeKey));
        button.Click += (_, _) =>
        {
            remove();
            _quickAttachmentNotes.Clear();
            RefreshQuickAttachments();
            Input.Focus();
        };
        row.Children.Add(button);
        return card;
    }
}

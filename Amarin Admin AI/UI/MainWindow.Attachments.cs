using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Amarin.Core;
using Amarin.Tools;
using Image = System.Windows.Controls.Image;

namespace Amarin.UI
{
    /// <summary>
    /// Вложения композера: перетаскивание, вставка, выбор файла из меню Actions и полоса
    /// карточек, которая растит рамку ввода.
    /// </summary>
    /// <remarks>
    /// Вложения двух видов, и пути у них разные. Картинку модель смотрит — она уходит частью
    /// <c>image_url</c>. Документ модель читает — он уходит частью <c>file</c>, а текст из PDF,
    /// DOCX и таблиц извлекает уже Venice на своей стороне. Поэтому здесь два списка и две
    /// проверки на входе, а не одна общая свалка.
    /// </remarks>
    [SupportedOSPlatform("windows")]
    public partial class MainWindow
    {
        private const double ThumbnailSize = 56;
        private const double FileCardWidth = 172;

        private readonly List<ImageAttachment> _pendingImages = [];
        private readonly List<FileAttachment> _pendingFiles = [];

        /// <summary>Почему вложения не взяли — показывается строкой под полосой.</summary>
        private readonly List<string> _attachmentNotes = [];

        private void AttachFileButton_Click(object sender, RoutedEventArgs e)
        {
            ActionsPopup.IsOpen = false;
            var dialog = ComposerAttachments.FilePicker();

            if (dialog.ShowDialog(this) == true)
            {
                AddAttachments(dialog.FileNames);
            }
        }

        private void Composer_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = HasDroppableAttachment(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Composer_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                AddAttachments(paths);
                return;
            }

            AddImage(ClipboardImages.TryRead(e.Data, Loc.Get("S.Attach.Dropped")));
        }

        /// <summary>internal ради теста: разбор переносимого объекта проверяется без окна.</summary>
        internal static bool HasDroppableAttachment(IDataObject data)
        {
            // Карточку файла из ленты тащат наружу, в другую программу, — не во вложения себе же.
            if (data.GetDataPresent(SavedFileActions.OwnDragFormat))
            {
                return false;
            }

            if (ClipboardImages.Contains(data))
            {
                return true;
            }

            // Любой файл принимаем к рассмотрению: отказ с внятной причиной полезнее, чем
            // перечёркнутый курсор без объяснений.
            return data.GetDataPresent(DataFormats.FileDrop);
        }

        /// <summary>Ctrl+V и Shift+Insert в композере: сперва вложения, иначе TextBox вставляет текст сам.</summary>
        private bool TryPasteAttachmentFromClipboard()
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    var paths = Clipboard.GetFileDropList().Cast<string?>()
                        .Where(path => path is not null)
                        .Select(path => path!)
                        .ToArray();
                    if (paths.Length > 0)
                    {
                        AddAttachments(paths);
                        return true;
                    }
                }

                // Через объект целиком, а не Clipboard.GetImage(): тот берёт CF_DIB, из которого
                // картинка приезжала прозрачной — серой плашкой в композере и чёрным у модели.
                var data = Clipboard.GetDataObject();
                if (ClipboardImages.Contains(data))
                {
                    AddImage(ClipboardImages.TryRead(data, Loc.Get("S.Attach.Pasted")));
                    return true;
                }
            }
            catch (ExternalException)
            {
                // Буфер держит другой процесс — уходим в обычную вставку текста.
            }

            return false;
        }

        private void AddAttachments(IEnumerable<string> paths)
        {
            _attachmentNotes.Clear();
            var beforeImages = _pendingImages.Count;
            var beforeFiles = _pendingFiles.Count;
            var media = new List<string>();
            ComposerAttachments.AddFiles(paths, _pendingImages, _pendingFiles, Note, media.Add);
            if (_pendingFiles.Count > beforeFiles)
            {
                WarmPendingDocuments();
            }

            // Одной очередью: каждая запись своим вызовом отменяла бы предыдущую.
            if (media.Count > 0)
            {
                Detached.Run(TranscribeMediaAsync(media), "transcribe_media");
            }

            RefreshAttachments();
            if (_pendingImages.Count > beforeImages || _pendingFiles.Count > beforeFiles)
            {
                _fox?.AttachmentAdded();
            }
        }

        /// <summary>
        /// Читает приложенные документы в фоне, пока человек дописывает сообщение: к отправке их
        /// текст уже готов, и отправка не ждёт разбора стостраничного PDF.
        /// </summary>
        private void WarmPendingDocuments()
        {
            if (_pendingFiles.Count > 0)
            {
                Detached.Run(DocumentDigest.WarmAsync([.. _pendingFiles], CancellationToken.None), "digest_warm");
            }
        }

        /// <summary>Готовое вложение из буфера или перетаскивания; <c>null</c> — разобрать не вышло.</summary>
        private void AddImage(ImageAttachment? attachment)
        {
            _attachmentNotes.Clear();
            if (ComposerAttachments.AddImage(attachment, _pendingImages, Note))
            {
                _fox?.AttachmentAdded();
            }

            RefreshAttachments();
        }

        private void Note(string text)
        {
            if (!_attachmentNotes.Contains(text))
            {
                _attachmentNotes.Add(text);
            }
        }

        private void RemovePendingImage(ImageAttachment attachment)
        {
            _pendingImages.Remove(attachment);
            _attachmentNotes.Clear();
            RefreshAttachments();
        }

        private void RemovePendingFile(FileAttachment attachment)
        {
            _pendingFiles.Remove(attachment);
            _attachmentNotes.Clear();
            RefreshAttachments();
        }

        private void ClearPendingAttachments()
        {
            if (_pendingImages.Count == 0 && _pendingFiles.Count == 0 && _pendingQuotes.Count == 0 &&
                _attachmentNotes.Count == 0)
            {
                return;
            }

            _pendingImages.Clear();
            _pendingFiles.Clear();

            // Цитаты — туда же: они указывают на ответы этого чата, и в соседнем чате номер
            // «@1» ссылался бы на сообщение, которого там нет.
            _pendingQuotes.Clear();
            _attachmentNotes.Clear();
            RefreshAttachments();
        }

        private void RefreshAttachments()
        {
            // Прикрепили или убрали — черновик чата (D12) запишется после паузы.
            NoteDraftChanged();
            AttachmentsPanel.Items.Clear();
            foreach (var attachment in _pendingImages)
            {
                AttachmentsPanel.Items.Add(CreateThumbnail(attachment));
            }

            foreach (var file in _pendingFiles)
            {
                AttachmentsPanel.Items.Add(CreateFileCard(file));
            }

            RefreshQuoteRows();

            var any = _pendingImages.Count > 0 || _pendingFiles.Count > 0 || _pendingQuotes.Count > 0;
            AttachmentsPanel.Visibility = _pendingImages.Count > 0 || _pendingFiles.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            AttachmentsHost.Visibility = any || _attachmentNotes.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            // Единственное место, где меняется наличие вложений — компактный режим слушает его
            // отсюда, а не с каждой точки добавления (перетаскивание, вставка, диалог файла).
            _compact?.SetHasAttachments(any);

            UpdateAttachmentWarning();
        }

        private void UpdateAttachmentWarning()
        {
            var notes = new List<string>(_attachmentNotes);

            // Модель можно сменить уже после того, как картинки прикрепили, — проверяем каждый раз.
            if (_pendingImages.Count > 0 && !CurrentModelSupportsVision())
            {
                notes.Add(Loc.Format(
                    "S.Attach.NoVision",
                    VeniceModelCatalog.GetDisplayName(CurrentModelId())));
            }

            // Подпись хода живёт здесь же: строка под композером одна, и два источника,
            // независимо дёргающие её видимость, гасили друг друга.
            if (Turns.NoticeFor(_session.Id) is { } notice &&
                !string.IsNullOrWhiteSpace(notice))
            {
                notes.Add(notice);
            }

            // И строка программы (NotifyStatus): её снимает только свой срок.
            if (!string.IsNullOrWhiteSpace(_statusNote))
            {
                notes.Add(_statusNote);
            }

            AttachmentsWarning.Text = string.Join(" ", notes);
            AttachmentsWarning.Visibility = notes.Count == 0
                ? Visibility.Collapsed
                : Visibility.Visible;

            if (notes.Count > 0 || VoicePreview.Visibility == Visibility.Visible)
            {
                AttachmentsHost.Visibility = Visibility.Visible;
            }
            else if (_pendingImages.Count == 0 && _pendingFiles.Count == 0 && _pendingQuotes.Count == 0)
            {
                AttachmentsHost.Visibility = Visibility.Collapsed;
            }
        }

        private bool CurrentModelSupportsVision()
        {
            var modelId = CurrentModelId();
            if (string.IsNullOrWhiteSpace(modelId) || VeniceModelCatalog.IsAuto(modelId))
            {
                // "auto" выбирается в момент отправки; ругаться на модель, которую никто не
                // выбирал, — шум.
                return true;
            }

            var info = _services?.Models.Find(modelId);

            // Неизвестная модель: лучше промолчать, чем кричать по ещё не загруженному каталогу.
            return info is null || VeniceModelCatalog.HasVision(info);
        }

        private FrameworkElement CreateThumbnail(ImageAttachment attachment)
        {
            var host = new Grid { Margin = new Thickness(0, 0, 6, 6) };

            var frame = new Border
            {
                Width = ThumbnailSize,
                Height = ThumbnailSize,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                ToolTip = attachment.Label
            };
            RoundedClip.SetRadius(frame, 6);
            frame.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                ShowAttachments(_pendingImages, _pendingImages.IndexOf(attachment));
            };
            frame.SetResourceReference(Border.BorderBrushProperty, "Border.Default");
            frame.SetResourceReference(Border.BackgroundProperty, "Bg.Card");

            if (TryDecode(attachment) is { } source)
            {
                frame.Child = new Image { Source = source, Stretch = Stretch.UniformToFill };
            }

            host.Children.Add(frame);
            host.Children.Add(CreateRemoveButton(() => RemovePendingImage(attachment), Loc.Get("S.Attach.RemoveImage")));
            return host;
        }

        /// <summary>
        /// Карточка документа: та же плитка, что у картинки, но вместо снимка — расширение,
        /// имя и размер. По клику файл открывается в системном приложении.
        /// </summary>
        private FrameworkElement CreateFileCard(FileAttachment attachment)
        {
            var host = new Grid { Margin = new Thickness(0, 0, 6, 6) };

            var frame = new Border
            {
                Width = FileCardWidth,
                Height = ThumbnailSize,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 0, 20, 0),
                Cursor = Cursors.Hand,
                ToolTip = DescribeFile(attachment)
            };
            frame.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                AttachmentOpener.Open(this, attachment);
            };
            RoundedClip.SetRadius(frame, 6);
            frame.SetResourceReference(Border.BorderBrushProperty, "Border.Default");
            frame.SetResourceReference(Border.BackgroundProperty, "Bg.Card");

            var rows = ChatMessageViews.FileCardRows(attachment.FileName, attachment.SizeBytes);
            rows.VerticalAlignment = VerticalAlignment.Center;
            frame.Child = rows;

            host.Children.Add(frame);
            host.Children.Add(CreateRemoveButton(() => RemovePendingFile(attachment), Loc.Get("S.Attach.RemoveFile")));
            return host;
        }

        /// <inheritdoc cref="AttachmentTypes.Badge"/>
        internal static string FileBadge(string fileName) => AttachmentTypes.Badge(fileName);

        /// <summary>Подсказка карточки: имя, размер и — пока файл на месте — путь к нему.</summary>
        internal static string DescribeFile(FileAttachment attachment)
        {
            var head = $"{attachment.FileName} - {AttachmentTypes.FormatSize(attachment.SizeBytes)}";
            var location = AttachmentOpener.DescribeLocation(attachment);
            return location is null
                ? $"{head}\n{Loc.Get("S.Attach.OpenFile")}"
                : $"{head}\n{location}\n{Loc.Get("S.Attach.OpenFile")}";
        }

        private static Button CreateRemoveButton(Action remove, string tooltip)
        {
            var glyph = new TextBlock
            {
                Text = "✕",
                FontSize = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");

            var button = new Button
            {
                Width = 16,
                Height = 16,
                Margin = new Thickness(0, -4, -4, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Cursor = Cursors.Hand,
                ToolTip = tooltip,
                Content = glyph,
                Template = BuildRemoveButtonTemplate()
            };
            button.Click += (_, _) => remove();
            return button;
        }

        private static ControlTemplate BuildRemoveButtonTemplate()
        {
            var border = new FrameworkElementFactory(typeof(Border));

            // Через ресурсы, а не кистями: захардкоженный крестик не перекрашивался в светлой теме.
            border.SetResourceReference(Border.BackgroundProperty, "Bg.Elevated");
            border.SetResourceReference(Border.BorderBrushProperty, "Border.Strong");
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));

            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);

            return new ControlTemplate(typeof(Button)) { VisualTree = border };
        }

        /// <summary>
        /// Декодированные вложения: отпечаток base64 и ширина показа — на готовую картинку.
        /// </summary>
        /// <remarks>
        /// Каждое открытие чата раскодировало все приложенные картинки заново — сперва base64
        /// в байты, потом байты в <see cref="BitmapImage"/>. Отпечаток дешевле декодирования на
        /// порядок, а картинки заморожены и общие. Блокировки нет и не нужно: миниатюры строятся
        /// только на UI-потоке.
        /// </remarks>
        private const int DecodedCacheCapacity = 32;
        private static readonly Dictionary<(string Stamp, int Width), BitmapImage?> DecodedCache = [];
        private static readonly Queue<(string Stamp, int Width)> DecodedCacheOrder = new();

        /// <summary>Декодирует сохранённое вложение для показа, в размере миниатюры.</summary>
        internal static BitmapImage? TryDecode(ImageAttachment attachment, int decodePixelWidth = 112)
        {
            ArgumentNullException.ThrowIfNull(attachment);

            var key = (Fingerprint(attachment.Base64), decodePixelWidth);
            if (DecodedCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var image = Decode(attachment.Base64, decodePixelWidth);

            DecodedCache[key] = image;
            DecodedCacheOrder.Enqueue(key);
            while (DecodedCacheOrder.Count > DecodedCacheCapacity)
            {
                DecodedCache.Remove(DecodedCacheOrder.Dequeue());
            }

            return image;
        }

        private static BitmapImage? Decode(string base64, int decodePixelWidth)
        {
            try
            {
                var bytes = Convert.FromBase64String(base64);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = new MemoryStream(bytes);
                if (decodePixelWidth > 0)
                {
                    image.DecodePixelWidth = decodePixelWidth;
                }

                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex) when (ex is FormatException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        private static string Fingerprint(string base64) =>
            Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(base64.AsSpan())));

    }
}

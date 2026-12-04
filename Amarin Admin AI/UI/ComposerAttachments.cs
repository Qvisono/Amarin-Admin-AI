using System.Runtime.InteropServices;
using Amarin.Core;
using Amarin.Tools;
using Microsoft.Win32;

namespace Amarin.UI;

/// <summary>Выбор и проверка изображений и документов для полей ввода чата.</summary>
internal static class ComposerAttachments
{
    private const int MaxImages = 10;
    internal const int MaxFiles = 5;

    // В сохранённой переписке документы занимают примерно на треть больше из-за base64.
    private const long MaxFileBytes = 10 * 1024 * 1024;
    private const long MaxTotalFileBytes = 20 * 1024 * 1024;

    internal static OpenFileDialog FilePicker() => new()
    {
        Title = Loc.Get("S.Attach.ChooseFiles"),
        Multiselect = true,
        Filter =
            Loc.Get("S.Attach.FilterAll") + "|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp;*.tif;*.tiff;" +
            "*.pdf;*.epub;*.docx;*.pptx;*.xlsx;*.xls;*.csv;*.tsv;*.txt;*.log;*.md;*.json;" +
            "*.xml;*.yaml;*.yml;*.html;*.htm;*.css;*.py;*.js;*.ts;*.tsx;*.jsx;*.cs;*.c;*.h;" +
            "*.cpp;*.hpp;*.java;*.go;*.rs;*.rb;*.php;*.swift;*.kt;*.sql;*.sh;*.ps1;*.toml;*.ini" +
            "|" + Loc.Get("S.Attach.FilterImages") + "|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp;*.tif;*.tiff" +
            "|" + Loc.Get("S.Attach.FilterDocuments") + "|*.pdf;*.epub;*.docx;*.pptx;*.xlsx;*.xls;*.csv;*.txt;*.md;*.json" +
            "|" + Loc.Get("S.Attach.FilterAnyFile") + "|*.*"
    };

    internal static void AddFiles(
        IEnumerable<string> paths,
        List<ImageAttachment> images,
        List<FileAttachment> files,
        Action<string> note,
        Action<string>? addMedia = null)
    {
        foreach (var path in paths)
        {
            if (ImageHelpers.IsImageFile(path))
            {
                AddImageFile(path, images, note);
            }
            else if (AttachmentTypes.IsSupportedDocument(path))
            {
                AddDocumentFile(path, files, note);
            }
            else if (addMedia is not null && MediaAudio.IsMedia(path))
            {
                addMedia(path);
            }
            else
            {
                note(Loc.Format("S.Attach.UnsupportedFormat", Path.GetFileName(path), AttachmentTypes.DescribeExtension(path)));
            }
        }
    }

    internal static bool AddImage(ImageAttachment? image, List<ImageAttachment> images, Action<string> note)
    {
        if (image is null)
        {
            note(Loc.Get("S.Attach.ClipboardUnreadable"));
            return false;
        }

        if (!HasImageRoom(images.Count, note))
        {
            return false;
        }

        images.Add(image);
        return true;
    }

    private static bool HasImageRoom(int count, Action<string> note)
    {
        if (count < MaxImages)
        {
            return true;
        }

        note(Loc.Format("S.Attach.TooManyImages", MaxImages));
        return false;
    }

    private static void AddImageFile(string path, List<ImageAttachment> images, Action<string> note)
    {
        if (!HasImageRoom(images.Count, note))
        {
            return;
        }

        try
        {
            if (ImageHelpers.FromFile(path) is { } image)
            {
                images.Add(image);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ExternalException)
        {
        }

        note(Loc.Format("S.Attach.NotAnImage", Path.GetFileName(path)));
    }

    private static void AddDocumentFile(string path, List<FileAttachment> files, Action<string> note)
    {
        var name = Path.GetFileName(path);
        if (files.Count >= MaxFiles)
        {
            note(Loc.Format("S.Attach.TooManyFiles", MaxFiles));
            return;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                note(Loc.Format("S.Attach.FileMissing", name));
                return;
            }

            if (info.Length > MaxFileBytes)
            {
                note(Loc.Format("S.Attach.FileTooBig", name, AttachmentTypes.FormatSize(info.Length),
                    AttachmentTypes.FormatSize(MaxFileBytes)));
                return;
            }

            var total = files.Sum(file => file.SizeBytes) + info.Length;
            if (total > MaxTotalFileBytes)
            {
                note(Loc.Format("S.Attach.TotalTooBig", name, AttachmentTypes.FormatSize(total),
                    AttachmentTypes.FormatSize(MaxTotalFileBytes)));
                return;
            }

            var bytes = File.ReadAllBytes(path);
            files.Add(new FileAttachment(Convert.ToBase64String(bytes), AttachmentTypes.GuessMimeType(path),
                name, info.Length, info.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            note(Loc.Format("S.Attach.FileUnreadable", name));
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Badlook.Core.Mail;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;

namespace Badlook.UI.ViewModels;

/// <summary>
/// An attachment shown in the reader. Content is loaded when opened or saved, unless it is
/// already in memory (a draft's own attachment).
/// </summary>
public sealed class AttachmentItemViewModel(Guid id, string fileName, string contentType, long size, byte[]? content = null)
{
    public Guid Id { get; } = id;

    public string FileName { get; } = fileName;

    public string ContentType { get; } = contentType;

    public byte[]? Content { get; } = content;

    public string SizeText { get; } = AttachmentFiles.FormatSize(size);

    public MaterialIconKind IconKind => AttachmentFiles.GetIcon(FileName, ContentType);

    public bool CanOpen => AttachmentFiles.CanOpen(FileName, ContentType);
    public string ToolTip => CanOpen ? $"Open {FileName}" : $"Save {FileName} as...";
}

/// <summary>
/// An attachment in a composer, with a button to remove it.
/// </summary>
public sealed class ComposerAttachmentViewModel
{
    public ComposerAttachmentViewModel(AttachmentData data, Action<ComposerAttachmentViewModel> remove)
    {
        Data = data;
        SizeText = AttachmentFiles.FormatSize(data.Size);
        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public AttachmentData Data { get; }

    public string FileName => Data.FileName;

    public string SizeText { get; }

    public MaterialIconKind IconKind => AttachmentFiles.GetIcon(Data.FileName, Data.ContentType);

    public ICommand RemoveCommand { get; }
}

public static class AttachmentFiles
{
    /// <summary>
    /// Many mail servers refuse messages above this.
    /// </summary>
    public const long DraftLimit = 40L * 1024 * 1024;
    public const int DraftCountLimit = 100;

    internal static async Task<byte[]> ReadForDraftAsync(Stream source, long remaining)
    {
        if (remaining < 0 || (source.CanSeek && source.Length - source.Position > remaining))
            throw new InvalidDataException();

        using var output = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining + 1)));
            if (count == 0) return output.ToArray();
            if (count > remaining) throw new InvalidDataException();
            output.Write(buffer, 0, count);
            remaining -= count;
        }
    }

    public const long LargeMessageBytes = 25L * 1024 * 1024;

    internal static Task MarkDownloadedAsync(string path) =>
        File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

    public static bool CanOpen(string name, string contentType)
    {
        if (name != SafeFileName(name) || name.Contains(':'))
            return false;
        var expected = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".txt" => "text/plain",
            _ => null
        };
        return expected != null && expected.Equals(contentType, StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesContent(string name, ReadOnlySpan<byte> bytes) =>
        Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".pdf" => bytes.StartsWith("%PDF-"u8),
            ".png" => RasterImage.MediaType(bytes) == "image/png",
            ".jpg" or ".jpeg" => RasterImage.MediaType(bytes) == "image/jpeg",
            ".gif" => RasterImage.MediaType(bytes) == "image/gif",
            ".txt" => !bytes.Contains((byte)0),
            _ => false
        };

    public static string FormatSize(long bytes)
    {
        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1024.0:0} KB"),
            _ => string.Create(CultureInfo.CurrentCulture, $"{bytes / (1024.0 * 1024):0.#} MB"),
        };
    }

    public static MaterialIconKind GetIcon(string fileName, string contentType)
    {
        var type = contentType.ToLowerInvariant();
        var extension = Path.GetExtension(fileName).ToLowerInvariant();

        if (type.StartsWith("image/"))
            return MaterialIconKind.FileImageOutline;
        if (type == "application/pdf" || extension == ".pdf")
            return MaterialIconKind.FilePdfBox;
        if (type.StartsWith("audio/"))
            return MaterialIconKind.FileMusicOutline;
        if (type.StartsWith("video/"))
            return MaterialIconKind.FileVideoOutline;
        if (type == "message/rfc822" || extension == ".eml")
            return MaterialIconKind.EmailOutline;
        if (extension is ".zip" or ".7z" or ".rar" or ".gz" or ".tar")
            return MaterialIconKind.FolderZipOutline;
        if (type.StartsWith("text/") || extension is ".doc" or ".docx" or ".odt" or ".rtf" or ".xls" or ".xlsx" or ".ods" or ".csv" or ".ppt" or ".pptx")
            return MaterialIconKind.FileDocumentOutline;

        return MaterialIconKind.FileOutline;
    }

    /// <summary>
    /// A file name safe to write: no folders, nothing the file system rejects.
    /// </summary>
    public static string SafeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        name = string.Concat(name.Where(c => !char.IsControl(c) &&
            char.GetUnicodeCategory(c) != UnicodeCategory.Format)).Trim().Trim('.').Trim();
        name = name.Replace(':', '_');
        if (System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]) *(\.|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            name = "_" + name;
        return string.IsNullOrWhiteSpace(name) ? "attachment" : name;
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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

    public string ToolTip => AttachmentFiles.IsProgram(FileName)
        ? $"{FileName}: a program file, so it can only be saved"
        : $"Open {FileName}";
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
    public const long LargeMessageBytes = 25L * 1024 * 1024;

    // Files that run code when opened; these are only saved, never opened from Badlook
    private static readonly HashSet<string> ProgramExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msp", ".bat", ".cmd", ".com", ".scr", ".pif", ".cpl", ".dll", ".sys",
        ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".reg", ".lnk", ".url",
        ".jar", ".apk", ".app", ".sh", ".bash", ".zsh", ".csh", ".run", ".bin", ".appimage", ".desktop",
        ".deb", ".rpm", ".py", ".pyw", ".pl", ".rb", ".php", ".iso", ".img",
    };

    public static bool IsProgram(string fileName)
    {
        return ProgramExtensions.Contains(Path.GetExtension(fileName));
    }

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

        name = name.Trim().TrimStart('.');
        return string.IsNullOrWhiteSpace(name) ? "attachment" : name;
    }
}

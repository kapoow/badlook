using System;
using Avalonia;
using Avalonia.Media;
using Badlook.Core.Mail;
using CommunityToolkit.Mvvm.ComponentModel;
using Material.Icons;

namespace Badlook.UI.ViewModels;

public enum SidebarItemKind
{
    UnifiedInbox,
    AccountHeader,
    Folder,
}

/// <summary>
/// One row in the sidebar: the unified inbox, an account heading, or a folder of an account.
/// </summary>
public sealed class FolderItemViewModel : ObservableObject
{
    private string _countText;
    private string? _syncHint;

    public string? SyncHint
    {
        get => _syncHint;
        private set => SetProperty(ref _syncHint, value);
    }

    public void UpdateSyncHint(MailFolder folder)
    {
        var time = folder.LastSuccessfulSync?.ToLocalTime().ToString("G") ?? "No successful sync recorded";
        SyncHint = (folder.IsMissing ? "Missing on server. " : "") + $"Last successful sync: {time}";
    }

    public FolderItemViewModel(
        Guid id,
        Guid accountId,
        string name,
        string countText,
        MailFolderRole role,
        SidebarItemKind kind = SidebarItemKind.Folder,
        IBrush? accountBrush = null)
    {
        Id = id;
        AccountId = accountId;
        Name = name;
        _countText = countText;
        Role = role;
        Kind = kind;
        AccountBrush = accountBrush ?? Brushes.Transparent;
    }

    public Guid Id { get; }

    public Guid AccountId { get; }

    public string Name { get; }

    public MailFolderRole Role { get; }

    public SidebarItemKind Kind { get; }

    public IBrush AccountBrush { get; }

    public string CountText
    {
        get => _countText;
        set
        {
            if (SetProperty(ref _countText, value))
            {
                OnPropertyChanged(nameof(HasCount));
            }
        }
    }

    public bool IsHeader => Kind == SidebarItemKind.AccountHeader;

    public bool IsSelectable => !IsHeader;

    /// <summary>
    /// Identifies the same sidebar entry across reloads.
    /// </summary>
    public (SidebarItemKind Kind, Guid Id) Key => (Kind, Id);

    public Thickness Indent => Kind == SidebarItemKind.Folder ? new Thickness(6, 0, 0, 0) : default;

    public bool HasCount => !string.IsNullOrEmpty(CountText);

    public MaterialIconKind IconKind => Kind switch
    {
        SidebarItemKind.UnifiedInbox => MaterialIconKind.InboxMultiple,
        SidebarItemKind.AccountHeader => MaterialIconKind.AccountCircle,
        _ => Role switch
        {
            MailFolderRole.Inbox => MaterialIconKind.Inbox,
            MailFolderRole.Sent => MaterialIconKind.Send,
            MailFolderRole.Drafts => MaterialIconKind.FileDocument,
            MailFolderRole.Trash => MaterialIconKind.Delete,
            MailFolderRole.Spam => MaterialIconKind.AlertOctagon,
            MailFolderRole.Archive => MaterialIconKind.Archive,
            _ => MaterialIconKind.Folder,
        },
    };
}

public sealed record MessageListItemViewModel(
    Guid Id,
    string Sender,
    string Subject,
    string PreviewText,
    string DateText,
    string FromText,
    string FullDateText,
    bool IsRead,
    bool IsFlagged,
    bool HasAttachments,
    string? BodyText,
    string? BodyHtml,
    Guid AccountId = default,
    string AccountName = "",
    IBrush? AccountBrush = null,
    bool ShowAccount = false,
    string ToText = "",
    string SenderAddress = "",
    bool IsDraft = false,
    Guid? DraftId = null,
    bool IsLocalDraft = false,
    string? DraftRecipients = null,
    Guid FolderId = default,
    MailingList? MailingList = null,
    bool CanDownload = false,
    uint ImapUid = 0,
    uint UidValidity = 0)
{
    /// <summary>The body would load remote images if allowed (worked out once per item).</summary>
    public bool HasRemoteImages { get; } = RemoteContent.HasRemoteImages(BodyHtml);

    /// <summary>
    /// The name in the message list: the sender, or for a draft who it is going to.
    /// </summary>
    public string ListSender => DraftRecipients ?? Sender;

    /// <summary>
    /// Ordinary mail gets reply/forward; drafts get "Edit draft" instead.
    /// </summary>
    public bool IsNotDraft => !IsDraft;

    public string? Location { get; init; }
    public string ListLocation => Location == null ? AccountName : $"{Location} · {AccountName}";

    // Muted avatar colours; white initials stay readable on all of them
    private static readonly IBrush[] AvatarBrushes =
    [
        Brush.Parse("#5B7DB8"), Brush.Parse("#4F9A86"), Brush.Parse("#B07A4F"), Brush.Parse("#8A6BB0"),
        Brush.Parse("#B0607E"), Brush.Parse("#4E8FA8"), Brush.Parse("#7F8A4F"), Brush.Parse("#9A6B5B"),
    ];

    public bool IsUnread => !IsRead;

    public FontWeight TitleWeight => IsRead ? FontWeight.Normal : FontWeight.SemiBold;

    public bool HasToText => !string.IsNullOrEmpty(ToText);

    // Shown next to the name; omitted when the name already is the address
    public string SenderAddressText =>
        string.IsNullOrEmpty(SenderAddress) || string.Equals(Sender, SenderAddress, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $"  {SenderAddress}";

    public string SenderInitials
    {
        get
        {
            var parts = Sender.Split([' ', '.', '_', '-', '@'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Length switch
            {
                0 => "?",
                1 => parts[0][..1].ToUpperInvariant(),
                _ => (parts[0][..1] + parts[1][..1]).ToUpperInvariant(),
            };
        }
    }

    public IBrush AvatarBrush
    {
        get
        {
            // Stable per sender, independent of process (string.GetHashCode is randomized)
            var key = string.IsNullOrEmpty(SenderAddress) ? Sender : SenderAddress.ToLowerInvariant();
            var hash = 0;
            foreach (var c in key)
            {
                hash = unchecked(hash * 31 + c);
            }

            return AvatarBrushes[(int)((uint)hash % AvatarBrushes.Length)];
        }
    }

    public bool HasHtmlBody => !string.IsNullOrEmpty(BodyHtml);

    public bool HasPlainTextBody => !HasHtmlBody && !string.IsNullOrEmpty(BodyText);

    public bool HasPreviewOnly => !HasHtmlBody && !HasPlainTextBody;
}

/// <summary>
/// An account choice in the compose form's From picker.
/// </summary>
public sealed record AccountOption(Guid Id, string Display, IBrush AccountBrush);

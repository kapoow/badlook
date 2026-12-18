using System;
using System.Collections.Generic;
using System.Linq;
using Badlook.Core.Mail;

namespace Badlook.UI.ViewModels;

/// <summary>
/// One role (Sent, Trash, ...) in the account dialog's Folders section: automatic, or a folder the user picks.
/// </summary>
public sealed class FolderRoleRowViewModel : ViewModelBase
{
    private FolderChoice _selected;

    public FolderRoleRowViewModel(MailFolderRole role, IReadOnlyList<MailFolder> folders)
    {
        Role = role;
        Choices =
        [
            FolderChoice.Automatic,
            .. folders
                .Where(folder => folder.Role != MailFolderRole.Inbox)
                .OrderBy(folder => folder.FullName, StringComparer.OrdinalIgnoreCase)
                .Select(folder => new FolderChoice(folder.Id, folder.FullName)),
        ];

        var chosen = folders.FirstOrDefault(folder => folder.Role == role && folder.RoleSource == MailFolderRoleSource.User);
        _selected = Choices.FirstOrDefault(choice => choice.FolderId == chosen?.Id && chosen != null) ?? FolderChoice.Automatic;
        Initial = _selected;

        // What "automatic" picks once the user's choice is taken away
        var automatic = FolderRoles.Choose(folders, role, null).FirstOrDefault(folder => folder.Role == role);
        AutomaticHint = automatic switch
        {
            { RoleSource: MailFolderRoleSource.Server } => $"Automatic: {automatic.FullName}, as announced by the server",
            { RoleSource: MailFolderRoleSource.Name } => $"Automatic: {automatic.FullName}, going by its name",
            _ when role == MailFolderRole.Archive => "Automatic: an Archive folder is created on the server the first time you archive",
            _ => "Automatic: none found on the server",
        };
    }

    public MailFolderRole Role { get; }

    public string Label => Role switch
    {
        MailFolderRole.Sent => "Sent",
        MailFolderRole.Drafts => "Drafts",
        MailFolderRole.Trash => "Trash",
        MailFolderRole.Archive => "Archive",
        MailFolderRole.Spam => "Spam",
        _ => Role.ToString(),
    };

    public IReadOnlyList<FolderChoice> Choices { get; }

    public FolderChoice Initial { get; }

    public FolderChoice Selected
    {
        get => _selected;
        set
        {
            if (value is not null && SetProperty(ref _selected, value))
            {
                OnPropertyChanged(nameof(Hint));
            }
        }
    }

    public bool IsChanged => Selected != Initial;

    public string AutomaticHint { get; }

    public string Hint => Selected == FolderChoice.Automatic ? AutomaticHint : "Chosen by you";
}

/// <param name="FolderId">The folder, or null for automatic.</param>
public sealed record FolderChoice(Guid? FolderId, string Display)
{
    public static FolderChoice Automatic { get; } = new(null, "Automatic");
}

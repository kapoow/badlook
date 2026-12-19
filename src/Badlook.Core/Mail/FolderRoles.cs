namespace Badlook.Core.Mail;

/// <summary>
/// Decides which folder is an account's Sent, Drafts, Trash, Archive and Spam folder.
/// In order: the user's choice, the role the server announces (IMAP SPECIAL-USE), then common
/// folder names for servers that announce nothing. Each role goes to one folder at most.
/// </summary>
public static class FolderRoles
{
    /// <summary>
    /// The roles a user can assign; the inbox is always the server's INBOX.
    /// </summary>
    public static IReadOnlyList<MailFolderRole> Assignable { get; } =
        [MailFolderRole.Sent, MailFolderRole.Drafts, MailFolderRole.Trash, MailFolderRole.Archive, MailFolderRole.Spam];

    // Compared with the folder's own name (last part of its path), ignoring case
    private static readonly Dictionary<string, MailFolderRole> KnownNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Sent"] = MailFolderRole.Sent,
        ["Sent Items"] = MailFolderRole.Sent,
        ["Sent Messages"] = MailFolderRole.Sent,
        ["Sent Mail"] = MailFolderRole.Sent,
        ["Skickat"] = MailFolderRole.Sent,
        ["Skickade"] = MailFolderRole.Sent,
        ["Skickade objekt"] = MailFolderRole.Sent,
        ["Skickade meddelanden"] = MailFolderRole.Sent,
        ["Drafts"] = MailFolderRole.Drafts,
        ["Draft"] = MailFolderRole.Drafts,
        ["Utkast"] = MailFolderRole.Drafts,
        ["Trash"] = MailFolderRole.Trash,
        ["Deleted"] = MailFolderRole.Trash,
        ["Deleted Items"] = MailFolderRole.Trash,
        ["Deleted Messages"] = MailFolderRole.Trash,
        ["Bin"] = MailFolderRole.Trash,
        ["Papperskorg"] = MailFolderRole.Trash,
        ["Papperskorgen"] = MailFolderRole.Trash,
        ["Borttaget"] = MailFolderRole.Trash,
        ["Borttagna objekt"] = MailFolderRole.Trash,
        ["Borttagna meddelanden"] = MailFolderRole.Trash,
        ["Archive"] = MailFolderRole.Archive,
        ["Archives"] = MailFolderRole.Archive,
        ["Arkiv"] = MailFolderRole.Archive,
        ["Spam"] = MailFolderRole.Spam,
        ["Junk"] = MailFolderRole.Spam,
        ["Junk E-mail"] = MailFolderRole.Spam,
        ["Junk Email"] = MailFolderRole.Spam,
        ["Junk Mail"] = MailFolderRole.Spam,
        ["Bulk Mail"] = MailFolderRole.Spam,
        ["Skräppost"] = MailFolderRole.Spam,
    };

    public static MailFolderRole GuessFromName(string name)
    {
        return KnownNames.GetValueOrDefault(name.Trim(), MailFolderRole.Unknown);
    }

    /// <summary>
    /// The account's folders with their effective <see cref="MailFolder.Role"/> and <see cref="MailFolder.RoleSource"/>.
    /// A folder keeps a user-chosen role; everything else is worked out again from the server role and the name.
    /// A missing folder is left as it is and takes no part, so its role can go to another folder meanwhile.
    /// </summary>
    public static IReadOnlyList<MailFolder> Resolve(IReadOnlyList<MailFolder> folders)
    {
        var ordered = folders.Where(folder => !folder.IsMissing).OrderBy(folder => folder.FullName, StringComparer.Ordinal).ToList();
        var result = folders.ToDictionary(folder => folder.Id, folder => folder.IsMissing ? folder : folder with
        {
            Role = MailFolderRole.Unknown,
            RoleSource = MailFolderRoleSource.Server,
        });
        var taken = new HashSet<MailFolderRole>();

        void Assign(MailFolder folder, MailFolderRole role, MailFolderRoleSource source)
        {
            if (role == MailFolderRole.Unknown || result[folder.Id].Role != MailFolderRole.Unknown || !taken.Add(role))
                return;

            result[folder.Id] = result[folder.Id] with { Role = role, RoleSource = source };
        }

        foreach (var folder in ordered.Where(folder => folder.ServerRole == MailFolderRole.Inbox))
            Assign(folder, MailFolderRole.Inbox, MailFolderRoleSource.Server);

        foreach (var folder in ordered.Where(folder => folder.RoleSource == MailFolderRoleSource.User && folder.Role != MailFolderRole.Inbox))
            Assign(folder, folder.Role, MailFolderRoleSource.User);

        foreach (var folder in ordered)
            Assign(folder, folder.ServerRole, MailFolderRoleSource.Server);

        foreach (var folder in ordered)
            Assign(folder, GuessFromName(folder.Name), MailFolderRoleSource.Name);

        return folders.Select(folder => result[folder.Id]).ToList();
    }

    /// <summary>
    /// The folders after the user picked <paramref name="folderId"/> for <paramref name="role"/>,
    /// or went back to automatic (null).
    /// </summary>
    public static IReadOnlyList<MailFolder> Choose(IReadOnlyList<MailFolder> folders, MailFolderRole role, Guid? folderId)
    {
        var updated = folders.Select(folder =>
        {
            // The role leaves any folder the user gave it before, and the picked folder loses its old choice
            if (folder.RoleSource == MailFolderRoleSource.User && (folder.Role == role || folder.Id == folderId))
                folder = folder with { RoleSource = MailFolderRoleSource.Server };

            return folder.Id == folderId
                ? folder with { Role = role, RoleSource = MailFolderRoleSource.User }
                : folder;
        }).ToList();

        return Resolve(updated);
    }
}

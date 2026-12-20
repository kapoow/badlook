namespace Badlook.Core.Mail;

/// <param name="Role">The folder's effective role, decided by <see cref="FolderRoles.Resolve"/>.</param>
/// <param name="ServerRole">The role the server announces for it (IMAP SPECIAL-USE), if any.</param>
/// <param name="RoleSource">Where <paramref name="Role"/> came from.</param>
/// <param name="IsMissing">Not on the server at the last folder sync. Its mail stays here, and its role is
/// kept for when it comes back, but it takes no role and no moves while it is gone.</param>
public sealed record MailFolder(
    Guid Id,
    Guid AccountId,
    string Name,
    string FullName,
    MailFolderRole Role,
    MailFolderRole ServerRole = MailFolderRole.Unknown,
    MailFolderRoleSource RoleSource = MailFolderRoleSource.Server,
    bool IsMissing = false,
    DateTimeOffset? LastSuccessfulSync = null
)
{
    /// <summary>The role it has now: none while it is missing.</summary>
    public MailFolderRole EffectiveRole => IsMissing ? MailFolderRole.Unknown : Role;
}

public enum MailFolderRoleSource
{
    /// <summary>Announced by the server (or no role at all).</summary>
    Server = 0,

    /// <summary>Guessed from the folder's name, for servers that don't announce roles.</summary>
    Name = 1,

    /// <summary>Chosen by the user; sync never changes it.</summary>
    User = 2,
}

public enum MailFolderRole
{
    Unknown = 0,
    Inbox = 1,
    Sent = 2,
    Archive = 3,
    Drafts = 4,
    Trash = 5,
    Spam = 6
}

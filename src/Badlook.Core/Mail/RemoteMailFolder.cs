namespace Badlook.Core.Mail;

/// <summary>
/// A folder as reported by the mail server, before it is stored locally.
/// </summary>
public sealed record RemoteMailFolder(
    string Name,
    string FullName,
    MailFolderRole Role
);

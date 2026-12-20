using Badlook.Core.Mail;

namespace Badlook.Core.Accounts;

/// <param name="ImapUseSsl">True: TLS from the start (port 993). False: STARTTLS, required.</param>
/// <param name="SmtpUseSsl">True: TLS from the start (port 465). False: STARTTLS, required (port 587).</param>
/// <param name="MailboxId">Which mailbox the local cache belongs to. A new one is issued when the account
/// is pointed at another mailbox, so work begun for the old one can't reach the new one.</param>
public sealed record MailAccount(
    Guid Id,
    string DisplayName,
    EmailAddress EmailAddress,
    string ImapHost,
    int ImapPort,
    bool ImapUseSsl,
    string SmtpHost,
    int SmtpPort,
    bool SmtpUseSsl,
    Guid MailboxId = default
)
{
    public bool HasSameServers(MailAccount other) =>
        string.Equals(ImapHost.Trim(), other.ImapHost.Trim(), StringComparison.OrdinalIgnoreCase)
        && ImapPort == other.ImapPort && ImapUseSsl == other.ImapUseSsl
        && string.Equals(SmtpHost.Trim(), other.SmtpHost.Trim(), StringComparison.OrdinalIgnoreCase)
        && SmtpPort == other.SmtpPort && SmtpUseSsl == other.SmtpUseSsl;

    /// <summary>
    /// Whether <paramref name="other"/> with <paramref name="username"/> could be another mailbox than this
    /// account with <paramref name="currentUsername"/>: another incoming server or login. Unknown counts as another.
    /// </summary>
    public bool IsOtherMailbox(string? currentUsername, MailAccount other, string username) =>
        !string.Equals(ImapHost.Trim(), other.ImapHost.Trim(), StringComparison.OrdinalIgnoreCase)
        || currentUsername == null
        || !string.Equals(currentUsername.Trim(), username.Trim(), StringComparison.OrdinalIgnoreCase);
}

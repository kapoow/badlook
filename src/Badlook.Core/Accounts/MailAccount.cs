using Badlook.Core.Mail;

namespace Badlook.Core.Accounts;

/// <param name="ImapUseSsl">True: TLS from the start (port 993). False: STARTTLS, required.</param>
/// <param name="SmtpUseSsl">True: TLS from the start (port 465). False: STARTTLS, required (port 587).</param>
public sealed record MailAccount(
    Guid Id,
    string DisplayName,
    EmailAddress EmailAddress,
    string ImapHost,
    int ImapPort,
    bool ImapUseSsl,
    string SmtpHost,
    int SmtpPort,
    bool SmtpUseSsl
);

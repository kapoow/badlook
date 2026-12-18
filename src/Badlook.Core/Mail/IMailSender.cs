using Badlook.Core.Accounts;

namespace Badlook.Core.Mail;

public interface IMailSender
{
    /// <summary>
    /// Sends the message through the account's outgoing server and returns the sent
    /// message in raw RFC 5322 form, for saving a copy to the Sent folder.
    /// </summary>
    Task<byte[]> SendAsync(
        MailAccount account,
        AccountCredentials credentials,
        OutgoingMailMessage message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Connects and logs in to the outgoing server without sending anything.
    /// Throws <see cref="MailServerException"/> if that fails.
    /// </summary>
    Task VerifyAsync(MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken = default);
}

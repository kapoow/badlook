using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Badlook.Mail.Smtp;

public sealed class SmtpMailSender(ServerCertificatePolicy? certificatePolicy = null) : IMailSender
{
    public async Task<byte[]> SendAsync(
        MailAccount account,
        AccountCredentials credentials,
        OutgoingMailMessage message,
        CancellationToken cancellationToken = default)
    {
        var mimeMessage = MimeMessageMapper.ToMimeMessage(message);

        using var client = new SmtpClient();
        await ConnectAsync(client, account, credentials, cancellationToken);
        await client.SendAsync(MimeKit.FormatOptions.Default, new SmtpSendRequest(mimeMessage), cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);

        // Bcc is not transmitted by SmtpClient, but is kept in this copy for the Sent folder
        using var stream = new MemoryStream();
        await mimeMessage.WriteToAsync(stream, cancellationToken);
        return stream.ToArray();
    }

    public async Task VerifyAsync(MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken = default)
    {
        using var client = new SmtpClient();
        await ConnectAsync(client, account, credentials, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    private Task ConnectAsync(SmtpClient client, MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken)
    {
        (certificatePolicy ?? ServerCertificatePolicy.Default).ApplyTo(client);
        return MailServerErrors.RunAsync(account.SmtpHost, account.SmtpPort, async () =>
        {
            await client.ConnectAsync(account.SmtpHost, account.SmtpPort, MailServerErrors.SecurityOptions(account.SmtpUseSsl), cancellationToken);
            await client.AuthenticateAsync(credentials.Username, credentials.Password, cancellationToken);
        });
    }
}

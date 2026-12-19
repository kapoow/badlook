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

        // Preserve Bcc in Sent and finish all local preparation before submitting.
        using var stream = new MemoryStream();
        await mimeMessage.WriteToAsync(stream, cancellationToken);
        var copy = stream.ToArray();

        // Capture every envelope recipient before removing private headers from SMTP DATA.
        var recipients = mimeMessage.To.Mailboxes.Concat(mimeMessage.Cc.Mailboxes)
            .Concat(mimeMessage.Bcc.Mailboxes).ToArray();
        mimeMessage.Bcc.Clear();
        mimeMessage.Headers.RemoveAll(MimeKit.HeaderId.Bcc);
        var request = new SmtpSendRequest(mimeMessage, mimeMessage.From.Mailboxes.Single(), recipients);

        using var client = new SmtpClient();
        await ConnectAsync(client, account, credentials, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await client.SendAsync(MimeKit.FormatOptions.Default, request, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or MailKit.ProtocolException
            or System.Net.Sockets.SocketException or OperationCanceledException)
        {
            throw new SubmissionUncertainException(ex);
        }

        // SMTP already accepted the message. QUIT cannot change that result.
        try { await client.DisconnectAsync(true, cancellationToken); }
        catch (Exception) { /* Dispose closes the transport. */ }
        return copy;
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

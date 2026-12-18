using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using MailKit.Net.Imap;

namespace Badlook.Mail.Imap;

public sealed class ImapMailServerConnector(ServerCertificatePolicy? certificatePolicy = null) : IMailServerConnector
{
    public async Task<IMailServerConnection> ConnectAsync(
        MailAccount account,
        AccountCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        var client = new ImapClient();
        (certificatePolicy ?? ServerCertificatePolicy.Default).ApplyTo(client);

        try
        {
            await MailServerErrors.RunAsync(account.ImapHost, account.ImapPort, async () =>
            {
                await client.ConnectAsync(
                    account.ImapHost,
                    account.ImapPort,
                    MailServerErrors.SecurityOptions(account.ImapUseSsl),
                    cancellationToken);

                await client.AuthenticateAsync(credentials.Username, credentials.Password, cancellationToken);
            });
        }
        catch
        {
            client.Dispose();
            throw;
        }

        return new ImapMailServerConnection(client);
    }
}

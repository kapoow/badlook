using Badlook.Core.Accounts;
using Badlook.Core.Mail;

namespace Badlook.Sync;

public sealed record MailSendResult(bool SavedToSentFolder);

/// <summary>
/// Sends mail through the account's outgoing server and saves a copy in its Sent folder.
/// </summary>
public sealed class MailSendService
{
    private readonly IAccountRepository _accountRepository;
    private readonly IMailFolderRepository _folderRepository;
    private readonly IMailSender _sender;
    private readonly IMailServerConnector _connector;
    private readonly ICredentialStore _credentialStore;

    public MailSendService(
        IAccountRepository accountRepository,
        IMailFolderRepository folderRepository,
        IMailSender sender,
        IMailServerConnector connector,
        ICredentialStore credentialStore)
    {
        _accountRepository = accountRepository;
        _folderRepository = folderRepository;
        _sender = sender;
        _connector = connector;
        _credentialStore = credentialStore;
    }

    /// <summary>
    /// Sends the message. Throws if sending fails. Failing to save the Sent copy afterwards
    /// is reported through the result instead, since the message has already gone out.
    /// </summary>
    public async Task<MailSendResult> SendAsync(
        Guid accountId,
        OutgoingMailMessage message,
        CancellationToken cancellationToken = default)
    {
        var account = await _accountRepository.GetByIdAsync(accountId, cancellationToken)
                      ?? throw new InvalidOperationException($"Account {accountId} not found.");

        var credentials = await _credentialStore.GetAsync(account, cancellationToken)
                          ?? throw new InvalidOperationException($"No credentials configured for {account.EmailAddress.Address}.");

        var rawMessage = await _sender.SendAsync(account, credentials, message, cancellationToken);
        Console.WriteLine($"Sent message '{message.Subject}' from {account.EmailAddress.Address}");

        // TODO: Servers like Gmail save sent mail themselves; this needs a per-account
        // setting once such accounts are supported, or the Sent folder gets duplicates.
        var saved = await SaveToSentFolderAsync(account, credentials, rawMessage, cancellationToken);
        return new MailSendResult(saved);
    }

    private async Task<bool> SaveToSentFolderAsync(
        MailAccount account,
        AccountCredentials credentials,
        byte[] rawMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            var sentFolder = await _folderRepository.GetByRoleAsync(account.Id, MailFolderRole.Sent, cancellationToken);
            if (sentFolder == null)
            {
                Console.WriteLine($"No Sent folder known for {account.EmailAddress.Address}; not saving a copy");
                return false;
            }

            await using var connection = await _connector.ConnectAsync(account, credentials, cancellationToken);
            await connection.AppendAsync(sentFolder.FullName, rawMessage, isRead: true, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"Failed to save sent message to Sent folder: {ex.Message}");
            return false;
        }
    }
}

using Badlook.Core.Accounts;
using Badlook.Core.Mail;

namespace Badlook.Sync;

/// <param name="ImapError">Why the incoming server failed, or null if it worked.</param>
/// <param name="SmtpError">Why the outgoing server failed, or null if it worked.</param>
public sealed record ConnectionTestResult(string? ImapError, string? SmtpError)
{
    public bool Succeeded => ImapError == null && SmtpError == null;
}

/// <summary>
/// An account (with its password, when known) to bring into the app, e.g. from the old .env setup.
/// </summary>
public sealed record AccountImport(MailAccount Account, AccountCredentials? Credentials);

/// <summary>
/// Adding, editing, testing and removing accounts. Passwords go to the credential store, never the database.
/// </summary>
public sealed class AccountSetupService
{
    private readonly IAccountRepository _accountRepository;
    private readonly ICredentialStore _credentialStore;
    private readonly IMailServerConnector _connector;
    private readonly IMailSender _sender;

    public AccountSetupService(
        IAccountRepository accountRepository,
        ICredentialStore credentialStore,
        IMailServerConnector connector,
        IMailSender sender)
    {
        _accountRepository = accountRepository;
        _credentialStore = credentialStore;
        _connector = connector;
        _sender = sender;
    }

    public Task<IReadOnlyList<MailAccount>> ListAsync(CancellationToken cancellationToken = default)
    {
        return _accountRepository.ListAsync(cancellationToken);
    }

    public Task<AccountCredentials?> GetCredentialsAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        return _credentialStore.GetAsync(account, cancellationToken);
    }

    /// <summary>
    /// Logs in to the incoming and outgoing servers, without changing anything.
    /// </summary>
    public async Task<ConnectionTestResult> TestAsync(
        MailAccount account,
        AccountCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        var imap = TryAsync(async () =>
        {
            await using var connection = await _connector.ConnectAsync(account, credentials, cancellationToken);
        });
        var smtp = TryAsync(() => _sender.VerifyAsync(account, credentials, cancellationToken));

        return new ConnectionTestResult(await imap, await smtp);
    }

    /// <summary>
    /// Adds or updates the account. <paramref name="credentials"/> null keeps the stored password
    /// (moved along if the address changed). Throws <see cref="InvalidOperationException"/> if another
    /// account already uses the address, and <see cref="CredentialStoreUnavailableException"/> if the
    /// password can't be stored; the account is not saved then.
    /// </summary>
    public async Task SaveAsync(MailAccount account, AccountCredentials? credentials, CancellationToken cancellationToken = default)
    {
        var accounts = await _accountRepository.ListAsync(cancellationToken);
        if (accounts.Any(other => other.Id != account.Id && other.EmailAddress.Equals(account.EmailAddress)))
            throw new InvalidOperationException($"{account.EmailAddress.Address} is already added.");

        var existing = accounts.FirstOrDefault(other => other.Id == account.Id);
        var addressChanged = existing != null && !existing.EmailAddress.Equals(account.EmailAddress);

        // Passwords are keyed by address, so a new address needs the password stored under it
        credentials ??= addressChanged ? await _credentialStore.GetAsync(existing!, cancellationToken) : null;
        if (credentials != null)
        {
            await _credentialStore.SaveAsync(account, credentials, cancellationToken);
        }

        await _accountRepository.UpsertAsync(account, cancellationToken);

        if (addressChanged)
        {
            await TryDeleteCredentialsAsync(existing!, cancellationToken);
        }
    }

    /// <summary>
    /// Removes the account and everything stored for it on this computer (mail, password).
    /// Nothing changes on the server.
    /// </summary>
    public async Task RemoveAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var account = await _accountRepository.GetByIdAsync(accountId, cancellationToken);
        if (account == null)
            return;

        await _accountRepository.DeleteAsync(accountId, cancellationToken);
        await TryDeleteCredentialsAsync(account, cancellationToken);
    }

    /// <summary>
    /// Brings accounts in from the old .env setup: missing accounts are added, and passwords are moved into
    /// the credential store when it has none for the account yet. Returns false if a password couldn't be
    /// stored, so the import should be tried again next time.
    /// </summary>
    public async Task<bool> ImportAsync(IReadOnlyList<AccountImport> imports, CancellationToken cancellationToken = default)
    {
        var existing = await _accountRepository.ListAsync(cancellationToken);
        var complete = true;

        foreach (var import in imports)
        {
            var account = existing.FirstOrDefault(other => other.EmailAddress.Equals(import.Account.EmailAddress));
            if (account == null)
            {
                account = import.Account;
                await _accountRepository.UpsertAsync(account, cancellationToken);
            }

            if (import.Credentials == null)
                continue;

            try
            {
                if (await _credentialStore.GetAsync(account, cancellationToken) == null)
                {
                    await _credentialStore.SaveAsync(account, import.Credentials, cancellationToken);
                }
            }
            catch (CredentialStoreUnavailableException ex)
            {
                Console.WriteLine($"Could not move the password for {account.EmailAddress.Address} into the credential store: {ex.Message}");
                complete = false;
            }
        }

        return complete;
    }

    private async Task TryDeleteCredentialsAsync(MailAccount account, CancellationToken cancellationToken)
    {
        try
        {
            await _credentialStore.DeleteAsync(account, cancellationToken);
        }
        catch (CredentialStoreUnavailableException ex)
        {
            // The account is gone either way; a leftover password only takes a little space in the keyring
            Console.WriteLine($"Could not delete the stored password for {account.EmailAddress.Address}: {ex.Message}");
        }
    }

    private static async Task<string?> TryAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (MailServerException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }
    }
}

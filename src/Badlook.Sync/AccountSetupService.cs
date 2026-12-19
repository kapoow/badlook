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
    /// Adds or updates the account. <paramref name="credentials"/> null keeps the stored login (moved along if
    /// the address changed). Another incoming server or username may be another mailbox: then the mail,
    /// folders and queued changes kept for the old one are removed, so nothing meant for it reaches the new one.
    /// Throws <see cref="InvalidOperationException"/> if another account already uses the address, and
    /// <see cref="CredentialStoreUnavailableException"/> if the password can't be stored; nothing is saved then.
    /// </summary>
    /// <returns>True if the account was pointed at another mailbox.</returns>
    public async Task<bool> SaveAsync(MailAccount account, AccountCredentials? credentials, CancellationToken cancellationToken = default)
    {
        var accounts = await _accountRepository.ListAsync(cancellationToken);
        if (accounts.Any(other => other.Id != account.Id && other.EmailAddress.Equals(account.EmailAddress)))
            throw new InvalidOperationException($"{account.EmailAddress.Address} is already added.");

        var existing = accounts.FirstOrDefault(other => other.Id == account.Id);
        if (existing == null && credentials == null)
            throw new InvalidOperationException("Enter the account password.");
        if (existing != null && credentials == null && !existing.HasSameServers(account))
            throw new InvalidOperationException("Re-enter the password for the new server settings.");

        // The stored login moves to a new address, and tells whether this still is the same mailbox
        var current = existing != null && (credentials != null || !existing.EmailAddress.Equals(account.EmailAddress))
            ? await _credentialStore.GetAsync(existing, cancellationToken)
            : null;
        credentials ??= current;
        var otherMailbox = existing != null && credentials != null
            && existing.IsOtherMailbox(current?.Username, account, credentials.Username);

        // Logins are stored per address and servers. The old one is removed only once the database
        // uses the new settings, so a crash in between can't pair a password with the wrong server.
        var sameKey = existing != null && existing.EmailAddress.Equals(account.EmailAddress) && existing.HasSameServers(account);
        if (credentials != null)
            await _credentialStore.SaveAsync(account, credentials, cancellationToken);

        try
        {
            if (otherMailbox)
                await _accountRepository.ReplaceMailboxAsync(account, cancellationToken);
            else
                await _accountRepository.UpsertAsync(account, cancellationToken);
        }
        catch (Exception ex)
        {
            // Keyring and SQLite cannot share a transaction. Compensate even on cancellation.
            if (credentials != null)
                await RestoreAsync(account, sameKey ? current : null);
            if (ex is OperationCanceledException or CredentialStoreUnavailableException) throw;
            throw new InvalidOperationException("Could not save the account. Check local storage and retry.", ex);
        }

        if (existing != null && !sameKey)
        {
            try
            {
                await _credentialStore.DeleteAsync(existing, CancellationToken.None);
            }
            catch (CredentialStoreUnavailableException ex)
            {
                // Unused from now on; removed with the account later
                Console.WriteLine($"Could not remove the login for the old account settings: {ex.GetType().Name}");
            }
        }

        return otherMailbox;
    }

    private async Task RestoreAsync(MailAccount account, AccountCredentials? previous)
    {
        try
        {
            if (previous == null)
                await _credentialStore.DeleteAsync(account);
            else
                await _credentialStore.SaveAsync(account, previous);
        }
        catch (CredentialStoreUnavailableException ex)
        {
            throw new CredentialStoreUnavailableException(
                "Could not restore the password. Unlock the system credential store and check the account before retrying.", ex);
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

        var previous = await _credentialStore.GetAsync(account, cancellationToken);
        if (previous != null)
            await _credentialStore.DeleteAsync(account, cancellationToken);
        try
        {
            await _accountRepository.DeleteAsync(accountId, cancellationToken);
        }
        catch
        {
            if (previous != null)
                await RestoreAsync(account, previous);
            throw;
        }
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

            if (import.Credentials == null || !account.HasSameServers(import.Account))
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
                Console.WriteLine($"Could not move the password for the account into the credential store: {ex.GetType().Name}");
                complete = false;
            }
        }

        return complete;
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
            return "Could not verify the connection. Check the server settings and try again.";
        }
    }
}

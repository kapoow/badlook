namespace Badlook.Core.Accounts;

/// <summary>
/// Where account passwords are kept: the operating system's credential store, never the database.
/// Credentials are kept per email address and server settings: they survive a rebuilt database, and saving
/// for new settings leaves those of the old ones in place until they are deleted.
/// </summary>
public interface ICredentialStore
{
    /// <summary>
    /// Returns the credentials for the account, or null if none are stored.
    /// Throws <see cref="CredentialStoreUnavailableException"/> if the store can't be reached.
    /// </summary>
    Task<AccountCredentials?> GetAsync(MailAccount account, CancellationToken cancellationToken = default);

    Task SaveAsync(MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken = default);

    Task DeleteAsync(MailAccount account, CancellationToken cancellationToken = default);
}

/// <summary>
/// The system credential store is missing or refused access (e.g. no keyring service on Linux,
/// or the keyring stayed locked).
/// </summary>
public sealed class CredentialStoreUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

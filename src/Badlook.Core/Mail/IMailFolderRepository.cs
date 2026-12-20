namespace Badlook.Core.Mail;

public interface IMailFolderRepository
{
    Task<IReadOnlyList<MailFolder>> ListByAccountAsync(Guid accountId, CancellationToken cancellationToken = default);

    Task<MailFolder?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<MailFolder?> GetByFullNameAsync(
        Guid accountId,
        string fullName,
        CancellationToken cancellationToken = default);

    Task<MailFolder?> GetByRoleAsync(
        Guid accountId,
        MailFolderRole role,
        CancellationToken cancellationToken = default);

    Task AddAsync(MailFolder folder, CancellationToken cancellationToken = default);

    Task UpsertAsync(MailFolder folder, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves an account's folder changes in one transaction: each folder in <paramref name="after"/> that is new or
    /// differs from its version in <paramref name="before"/>. Returns false, saving nothing, if any of those folders
    /// changed in the store since <paramref name="before"/> was read (e.g. a role chosen during a sync).
    /// With <paramref name="fromServer"/> (folders read from that account's server) throws
    /// <see cref="MailboxChangedException"/> if the account now uses another mailbox.
    /// </summary>
    Task<bool> SaveChangesAsync(
        IReadOnlyList<MailFolder> before,
        IReadOnlyList<MailFolder> after,
        Accounts.MailAccount? fromServer = null,
        CancellationToken cancellationToken = default);

    Task<MailFolderSyncState?> GetSyncStateAsync(Guid folderId, CancellationToken cancellationToken = default);

    Task SetSyncStateAsync(Guid folderId, MailFolderSyncState? state, CancellationToken cancellationToken = default, DateTimeOffset? successfulAt = null);
}

/// <summary>
/// The account was pointed at another mailbox while work for the old one was under way.
/// </summary>
public sealed class MailboxChangedException() : InvalidOperationException("The account now uses another mailbox.");

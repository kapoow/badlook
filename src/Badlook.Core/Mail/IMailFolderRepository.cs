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
    /// Like <see cref="UpsertAsync"/>, for a folder read from <paramref name="account"/>'s server. Throws
    /// <see cref="MailboxChangedException"/> if the account now uses another mailbox.
    /// </summary>
    Task UpsertFromServerAsync(MailFolder folder, Accounts.MailAccount account, CancellationToken cancellationToken = default);

    Task<MailFolderSyncState?> GetSyncStateAsync(Guid folderId, CancellationToken cancellationToken = default);

    Task SetSyncStateAsync(Guid folderId, MailFolderSyncState? state, CancellationToken cancellationToken = default);
}

/// <summary>
/// The account was pointed at another mailbox while work for the old one was under way.
/// </summary>
public sealed class MailboxChangedException() : InvalidOperationException("The account now uses another mailbox.");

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

    Task<MailFolderSyncState?> GetSyncStateAsync(Guid folderId, CancellationToken cancellationToken = default);

    Task SetSyncStateAsync(Guid folderId, MailFolderSyncState? state, CancellationToken cancellationToken = default);
}

namespace Badlook.Core.Accounts;

public interface IAccountRepository
{
    Task<MailAccount?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MailAccount>> ListAsync(CancellationToken cancellationToken = default);

    Task UpsertAsync(MailAccount account, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}

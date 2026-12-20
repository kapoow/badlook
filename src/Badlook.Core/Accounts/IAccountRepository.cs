namespace Badlook.Core.Accounts;

public interface IAccountRepository
{
    Task<IReadOnlyList<PendingLoginCleanup>> ListLoginCleanupAsync();

    Task CompleteLoginCleanupAsync(long id);

    Task<MailAccount?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MailAccount>> ListAsync(CancellationToken cancellationToken = default);

    Task UpsertAsync(MailAccount account, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Points the account at another mailbox in one transaction: saves <paramref name="account"/> with a new
    /// mailbox id and removes the old mailbox's folders, mail and queued changes. Local drafts stay, detached
    /// from the old server copies; drafts that only waited for their old server copy to be removed go away.
    /// Returns the account as saved.
    /// </summary>
    Task<MailAccount> ReplaceMailboxAsync(MailAccount account, CancellationToken cancellationToken = default);
}

public sealed record PendingLoginCleanup(long Id, MailAccount Previous);

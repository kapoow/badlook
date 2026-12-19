using Badlook.Core.Mail;

namespace Badlook.Sync;

/// <summary>
/// Lets the user pick which folder is an account's Sent, Drafts, Trash, Archive or Spam folder,
/// overriding what the server announces or the folder names suggest.
/// </summary>
public sealed class FolderRoleService
{
    private readonly IMailFolderRepository _folderRepository;

    public FolderRoleService(IMailFolderRepository folderRepository)
    {
        _folderRepository = folderRepository;
    }

    /// <summary>
    /// The account's folders on the server (not those gone at the last sync).
    /// </summary>
    public async Task<IReadOnlyList<MailFolder>> ListFoldersAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        return (await _folderRepository.ListByAccountAsync(accountId, cancellationToken)).Where(folder => !folder.IsMissing).ToList();
    }

    /// <summary>
    /// Uses <paramref name="folderId"/> for <paramref name="role"/>, or goes back to automatic (null).
    /// Every folder's role changes at once; if a sync changed the folders meanwhile, the choice is applied
    /// to what is stored now. Throws <see cref="InvalidOperationException"/> if that keeps happening.
    /// </summary>
    public async Task ChooseAsync(Guid accountId, MailFolderRole role, Guid? folderId, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var folders = await _folderRepository.ListByAccountAsync(accountId, cancellationToken);
            if (await _folderRepository.SaveChangesAsync(folders, FolderRoles.Choose(folders, role, folderId), cancellationToken: cancellationToken))
                return;
        }

        throw new InvalidOperationException("The folders kept changing. Try choosing the folder again.");
    }
}

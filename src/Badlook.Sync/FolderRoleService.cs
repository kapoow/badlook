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

    public Task<IReadOnlyList<MailFolder>> ListFoldersAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        return _folderRepository.ListByAccountAsync(accountId, cancellationToken);
    }

    /// <summary>
    /// Uses <paramref name="folderId"/> for <paramref name="role"/>, or goes back to automatic (null).
    /// </summary>
    public async Task ChooseAsync(Guid accountId, MailFolderRole role, Guid? folderId, CancellationToken cancellationToken = default)
    {
        var folders = await _folderRepository.ListByAccountAsync(accountId, cancellationToken);
        var before = folders.ToDictionary(folder => folder.Id);

        foreach (var folder in FolderRoles.Choose(folders, role, folderId))
        {
            if (before[folder.Id] != folder)
            {
                await _folderRepository.UpsertAsync(folder, cancellationToken);
            }
        }
    }
}

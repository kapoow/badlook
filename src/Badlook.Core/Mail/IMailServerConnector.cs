using Badlook.Core.Accounts;

namespace Badlook.Core.Mail;

public interface IMailServerConnector
{
    /// <summary>
    /// Connects and authenticates to the account's incoming mail server.
    /// Throws <see cref="MailServerException"/> if connecting or logging in fails.
    /// </summary>
    Task<IMailServerConnection> ConnectAsync(
        MailAccount account,
        AccountCredentials credentials,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// An authenticated connection to an incoming mail server. Folders are addressed by full name.
/// </summary>
public interface IMailServerConnection : IAsyncDisposable
{
    /// <summary>
    /// Lists the inbox and the selectable top-level folders.
    /// </summary>
    Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the folder's UIDs and message flags, or returns null if the folder cannot be opened.
    /// If <paramref name="since"/> matches the folder's UIDVALIDITY and the server supports
    /// CONDSTORE, only flags changed since that checkpoint are returned.
    /// </summary>
    Task<RemoteFolderState?> GetFolderStateAsync(
        string folderFullName,
        MailFolderSyncState? since,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams one message at a time. A manual download must specify the expected UIDVALIDITY
    /// and exactly one UID. Oversized messages return a metadata-only record.
    /// </summary>
    IAsyncEnumerable<RemoteMailMessage> FetchMessagesAsync(
        string folderFullName, uint expectedValidity,
        IReadOnlyCollection<uint> uids,
        CancellationToken cancellationToken = default,
        bool manual = false);

    /// <summary>
    /// Fetches only the mailing-list headers of the given messages (for messages cached before they were stored).
    /// </summary>
    Task<IReadOnlyList<MailingListHeaders>> FetchListHeadersAsync(
        string folderFullName, uint expectedValidity,
        IReadOnlyCollection<uint> uids,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a raw RFC 5322 message in the folder (e.g. a copy of a sent message).
    /// </summary>
    Task AppendAsync(
        string folderFullName,
        byte[] rawMessage,
        bool isRead,
        CancellationToken cancellationToken = default);

    Task SetReadStateAsync(
        string folderFullName, uint expectedValidity,
        uint uid,
        bool isRead,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the draft in the folder (marked as a read draft and tagged with <paramref name="draftId"/>),
    /// then removes older copies of the same draft and the message <paramref name="replacesUid"/>.
    /// </summary>
    Task<DraftSaveResult> SaveDraftAsync(
        string folderFullName, uint expectedValidity,
        OutgoingMailMessage message,
        Guid draftId,
        uint? replacesUid,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a message to another folder (IMAP MOVE, or copy and delete where MOVE is missing).
    /// </summary>
    Task<MessageMoveResult> MoveAsync(
        string sourceFolderFullName, uint expectedValidity,
        uint uid,
        string targetFolderFullName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a message for good. Returns false if it was already gone.
    /// </summary>
    Task<bool> DeleteMessageAsync(string folderFullName, uint expectedValidity, uint uid, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates and subscribes a folder at the top of the account's folders (marking its role where the
    /// server supports that), or returns the existing one with that name.
    /// </summary>
    Task<RemoteMailFolder> CreateFolderAsync(string name, MailFolderRole role, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes every copy of the draft from the folder, and the message <paramref name="uid"/>.
    /// Returns the UIDs removed.
    /// </summary>
    Task<IReadOnlyList<uint>> DeleteDraftAsync(
        string folderFullName, uint expectedValidity,
        Guid draftId,
        uint? uid,
        CancellationToken cancellationToken = default);
}

/// <param name="Uid">The new copy's UID, when the server reports it (UIDPLUS).</param>
/// <param name="RemovedUids">Older copies removed from the folder.</param>
public sealed record DraftSaveResult(uint? Uid, IReadOnlyList<uint> RemovedUids);

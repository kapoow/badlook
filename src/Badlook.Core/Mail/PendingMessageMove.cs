namespace Badlook.Core.Mail;

public readonly record struct MessageLocation(Guid Id, Guid AccountId, Guid FolderId, uint ImapUid, uint UidValidity)
{
    public static MessageLocation From(MailMessage message) =>
        new(message.Id, message.AccountId, message.FolderId, message.ImapUid, message.UidValidity);
}

public enum MessageMoveKind
{
    /// <summary>To <see cref="PendingMessageMove.TargetFolderId"/>.</summary>
    ToFolder = 1,

    /// <summary>To the account's folder for <see cref="PendingMessageMove.TargetRole"/>, created on the server if missing (Archive).</summary>
    ToRole = 2,

    /// <summary>Removed from the server for good (deleting from Trash).</summary>
    DeletePermanently = 3,
}

/// <summary>
/// A move (or permanent delete) done locally and not yet confirmed by the server. The message stays
/// stored in its old folder, hidden from lists, until the server has done the same.
/// </summary>
public sealed record PendingMessageMove(
    Guid MessageId,
    Guid AccountId,
    Guid FolderId,
    uint ImapUid,
    MessageMoveKind Kind,
    Guid? TargetFolderId,
    MailFolderRole TargetRole,
    int Attempts,
    string? LastError,
    uint UidValidity = 0,
    string Subject = "");

/// <param name="Found">False if the message wasn't in the source folder any more (moved or deleted elsewhere).</param>
/// <param name="NewUid">Its UID in the target folder, when the server reports it (UIDPLUS).</param>
public sealed record MessageMoveResult(bool Found, uint? NewUid, uint TargetUidValidity = 0);

namespace Badlook.Core.Mail;

/// <summary>A pending action detached from a retired UID. Never replay it on a new message.</summary>
public sealed record SyncConflict(long Id, Guid AccountId, string Folder, string Subject, MessageFlagKind? Flag,
    bool? Value, MessageMoveKind? Move, string? Target, MailFolderRole? Role);

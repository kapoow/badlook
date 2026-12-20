namespace Badlook.Core.Mail;

public enum MessageFlagKind
{
    Seen = 1,
    Flagged = 2,
}

/// <summary>
/// A local flag change that has not been confirmed by the server yet.
/// There is at most one per message and flag; a newer change replaces the older one.
/// </summary>
public sealed record PendingFlagChange(
    Guid MessageId,
    Guid AccountId,
    Guid FolderId,
    uint ImapUid,
    MessageFlagKind Flag,
    bool Value,
    int Attempts,
    string? LastError,
    uint UidValidity = 0,
    string Subject = ""
);

namespace Badlook.Core.Mail;

public sealed record MessageFlagState(
    uint Uid,
    bool IsRead,
    bool IsFlagged
);

namespace Badlook.Core.Mail;

/// <summary>
/// What the local store last saw of a server folder. HighestModSeq is null when the
/// server doesn't support CONDSTORE.
/// </summary>
public sealed record MailFolderSyncState(
    uint UidValidity,
    ulong? HighestModSeq
);

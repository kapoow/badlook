namespace Badlook.Core.Mail;

/// <summary>
/// The state of a server folder at the time of a sync.
/// </summary>
/// <param name="Uids">Every message UID currently in the folder.</param>
/// <param name="Flags">
/// Flag states. When <paramref name="FlagsAreChangesOnly"/> is true this only contains
/// messages whose flags changed since the requested checkpoint; otherwise every message.
/// </param>
public sealed record RemoteFolderState(
    uint UidValidity,
    ulong? HighestModSeq,
    IReadOnlyList<uint> Uids,
    IReadOnlyList<MessageFlagState> Flags,
    bool FlagsAreChangesOnly
);

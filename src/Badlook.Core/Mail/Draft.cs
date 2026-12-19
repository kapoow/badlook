namespace Badlook.Core.Mail;

/// <summary>
/// A message being written. Saved locally first, then copied to the account's Drafts folder.
/// <see cref="Revision"/> counts local saves; <see cref="UploadedRevision"/> is the last one the server has.
/// Recipients are address-list strings as typed, so half-written addresses are kept.
/// </summary>
/// <param name="AccountId">The account to send from; null until one is chosen.</param>
/// <param name="SourceKey">Identifies a reply/forward of a specific message, so it is not opened twice.</param>
/// <param name="IsOpen">Shown in a composer; reopened when the app starts.</param>
/// <param name="UploadedFolderId">The Drafts folder holding the server copy, if any.</param>
/// <param name="ReplacesFolderId">With <paramref name="ReplacesUid"/>: a draft from another mail program
/// that this one continues, removed from the server once this draft is uploaded or discarded.</param>
/// <param name="IsDeleted">Sent or discarded; the row stays until the server copy is removed.</param>
/// <param name="Body">The message as plain text; with <paramref name="BodyHtml"/>, the plain-text version of it.</param>
/// <param name="BodyHtml">The message as the editor's HTML; null for drafts written before HTML compose.</param>
/// <param name="SendMessageId">Set while the draft may have been sent under this Message-Id: sending began
/// and its outcome is unknown. Sending it again reuses the id.</param>
public sealed record Draft(
    Guid Id,
    Guid? AccountId,
    string To,
    string Cc,
    string Bcc,
    string Subject,
    string Body,
    string? InReplyTo,
    IReadOnlyList<string> References,
    string? SourceKey,
    bool IsOpen,
    int Revision,
    int UploadedRevision,
    Guid? UploadedFolderId,
    Guid? ReplacesFolderId,
    uint? ReplacesUid,
    bool IsDeleted,
    DateTimeOffset UpdatedAt,
    string? BodyHtml = null,
    uint ReplacesUidValidity = 0,
    string? SendMessageId = null)
{
    /// <summary>
    /// Header that tags every server copy of a draft with its id, so older copies can be found and replaced.
    /// </summary>
    public const string ServerHeader = "X-Badlook-Draft-Id";

    public bool NeedsUpload => !IsDeleted && AccountId != null && Revision > UploadedRevision;

    public bool HasServerCopy => UploadedFolderId != null || ReplacesUid != null;
}

/// <summary>
/// What the user edits in a draft; saving it creates the draft or updates its content.
/// Attachments are matched by id, so saving again only stores newly added ones.
/// </summary>
public sealed record DraftContent(
    Guid Id,
    Guid? AccountId,
    string To,
    string Cc,
    string Bcc,
    string Subject,
    string Body,
    string? InReplyTo,
    IReadOnlyList<string> References,
    string? SourceKey,
    IReadOnlyList<AttachmentData>? Attachments = null,
    string? BodyHtml = null);

namespace Badlook.Core.Mail;

/// <summary>
/// A message as fetched from the mail server, before it is assigned to a local account and folder.
/// </summary>
/// <summary>
/// A message's <c>List-Unsubscribe</c> and <c>List-Unsubscribe-Post</c> headers, empty when it has none.
/// </summary>
public sealed record MailingListHeaders(uint Uid, string ListUnsubscribe, string ListUnsubscribePost);

public sealed record RemoteMailMessage(
    uint Uid,
    string MessageId,
    string Subject,
    EmailAddress From,
    DateTimeOffset Date,
    bool IsRead,
    bool IsFlagged,
    bool HasAttachments,
    string PreviewText,
    string? BodyText,
    string? BodyHtml,
    IReadOnlyList<EmailAddress>? To = null,
    IReadOnlyList<EmailAddress>? Cc = null,
    IReadOnlyList<EmailAddress>? ReplyTo = null,
    IReadOnlyList<string>? References = null,
    IReadOnlyList<EmailAddress>? Bcc = null,
    string? InReplyTo = null,
    Guid? DraftId = null,
    IReadOnlyList<AttachmentData>? Attachments = null,
    string? ListUnsubscribe = null,
    string? ListUnsubscribePost = null,
    MessageDownload Download = MessageDownload.Complete
);

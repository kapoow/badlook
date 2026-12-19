namespace Badlook.Core.Mail;

public enum MessageDownload { Complete, Deferred, Unavailable }

/// <summary>
/// A locally stored message. The recipient and threading fields are null when unknown
/// (messages cached before they were stored) or absent.
/// </summary>
/// <param name="Bcc">Only known for our own drafts and sent copies.</param>
/// <param name="DraftId">Set on server copies of drafts saved by Badlook (<see cref="Draft.ServerHeader"/>).</param>
/// <param name="ListUnsubscribe">The <c>List-Unsubscribe</c> header: empty when the message has none, null when not
/// fetched yet (messages cached before it was stored). See <see cref="MailingList"/>.</param>
/// <param name="ListUnsubscribePost">The <c>List-Unsubscribe-Post</c> header, under the same rules.</param>
public sealed record MailMessage(
    Guid Id,
    Guid AccountId,
    Guid FolderId,
    uint ImapUid,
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
    string? ListUnsubscribe = null,
    string? ListUnsubscribePost = null,
    MessageDownload Download = MessageDownload.Complete,
    uint UidValidity = 0
)
{
    // No trusted verification of both signed headers yet. Only offer manual options.
    public MailingList? MailingList => MailingList.Parse(ListUnsubscribe, listUnsubscribePost: null);
}

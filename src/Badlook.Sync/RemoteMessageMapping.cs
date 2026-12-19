using Badlook.Core.Mail;

namespace Badlook.Sync;

internal static class RemoteMessageMapping
{
    /// <summary>
    /// A downloaded message as a new local message in the given account and folder.
    /// </summary>
    public static MailMessage ToLocal(RemoteMailMessage remote, Guid accountId, Guid folderId)
    {
        return new MailMessage(
            Guid.NewGuid(),
            accountId,
            folderId,
            remote.Uid,
            remote.MessageId,
            remote.Subject,
            remote.From,
            remote.Date,
            remote.IsRead,
            remote.IsFlagged,
            remote.HasAttachments,
            remote.PreviewText,
            remote.BodyText,
            remote.BodyHtml,
            remote.To,
            remote.Cc,
            remote.ReplyTo,
            remote.References,
            remote.Bcc,
            remote.InReplyTo,
            remote.DraftId,
            remote.ListUnsubscribe,
            remote.ListUnsubscribePost,
            remote.Download);
    }
}

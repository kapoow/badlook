using System.Net;
using System.Text.RegularExpressions;
using Badlook.Core.Mail;
using MimeKit;
using MimeKit.Utils;

namespace Badlook.Mail;

internal static class MimeMessageMapper
{
    private const int MaxPreviewLength = 120;

    public static readonly string[] ListHeaderNames = ["List-Unsubscribe", "List-Unsubscribe-Post"];

    /// <summary>The mailing-list headers, unfolded; empty strings when the message has none.</summary>
    public static MailingListHeaders ToListHeaders(uint uid, HeaderList headers) =>
        new(uid, HeaderValue(headers, ListHeaderNames[0]), HeaderValue(headers, ListHeaderNames[1]));

    private static string HeaderValue(HeaderList headers, string name) =>
        headers[name] is { } value ? Regex.Replace(value, @"\r?\n[ \t]*", " ").Trim() : string.Empty;

    public static RemoteMailMessage ToRemoteMessage(uint uid, MimeMessage mimeMessage, bool isRead, bool isFlagged)
    {
        var from = mimeMessage.From.Mailboxes.FirstOrDefault();
        var fromAddress = from != null
            ? new EmailAddress(from.Address, from.Name)
            : new EmailAddress("unknown@unknown.com", "Unknown");

        return new RemoteMailMessage(
            uid,
            mimeMessage.MessageId ?? Guid.NewGuid().ToString(),
            mimeMessage.Subject ?? "(No subject)",
            fromAddress,
            mimeMessage.Date,
            isRead,
            isFlagged,
            mimeMessage.Attachments.Any(),
            ExtractPreviewText(mimeMessage),
            mimeMessage.TextBody,
            mimeMessage.HtmlBody,
            ToEmailAddresses(mimeMessage.To),
            ToEmailAddresses(mimeMessage.Cc),
            ToEmailAddresses(mimeMessage.ReplyTo),
            mimeMessage.References.ToList(),
            ToEmailAddresses(mimeMessage.Bcc),
            mimeMessage.InReplyTo,
            Guid.TryParse(mimeMessage.Headers[Draft.ServerHeader], out var draftId) ? draftId : null,
            ExtractAttachments(mimeMessage),
            HeaderValue(mimeMessage.Headers, ListHeaderNames[0]),
            HeaderValue(mimeMessage.Headers, ListHeaderNames[1]));
    }

    private static List<AttachmentData> ExtractAttachments(MimeMessage mimeMessage)
    {
        var attachments = new List<AttachmentData>();
        foreach (var entity in mimeMessage.Attachments)
        {
            using var stream = new MemoryStream();
            string fileName;

            switch (entity)
            {
                case MessagePart { Message: { } attached } messagePart:
                    // A forwarded email: kept whole, so it opens in a mail program
                    attached.WriteTo(stream);
                    fileName = messagePart.ContentDisposition?.FileName
                               ?? $"{(string.IsNullOrWhiteSpace(attached.Subject) ? "message" : attached.Subject)}.eml";
                    break;
                case MimePart { Content: { } content } part:
                    content.DecodeTo(stream);
                    fileName = part.FileName ?? "attachment";
                    break;
                default:
                    continue;
            }

            attachments.Add(new AttachmentData(Guid.NewGuid(), fileName, entity.ContentType.MimeType, stream.ToArray()));
        }

        return attachments;
    }

    /// <summary>
    /// A draft's server copy: the message as it would be sent, tagged with the draft id.
    /// </summary>
    public static MimeMessage ToDraftMimeMessage(OutgoingMailMessage message, Guid draftId)
    {
        var mimeMessage = ToMimeMessage(message);
        mimeMessage.Headers.Add(Draft.ServerHeader, draftId.ToString("D"));
        return mimeMessage;
    }

    public static MimeMessage ToMimeMessage(OutgoingMailMessage message)
    {
        var mimeMessage = new MimeMessage();
        mimeMessage.From.Add(ToMailboxAddress(message.From));
        mimeMessage.To.AddRange(message.To.Select(ToMailboxAddress));
        mimeMessage.Cc.AddRange(message.Cc.Select(ToMailboxAddress));
        mimeMessage.Bcc.AddRange(message.Bcc.Select(ToMailboxAddress));
        mimeMessage.Subject = message.Subject;
        mimeMessage.Date = DateTimeOffset.Now;
        mimeMessage.MessageId = MimeUtils.GenerateMessageId(message.From.Address[(message.From.Address.IndexOf('@') + 1)..]);

        if (!string.IsNullOrWhiteSpace(message.InReplyTo))
        {
            mimeMessage.InReplyTo = message.InReplyTo;
        }

        foreach (var reference in message.References ?? [])
        {
            mimeMessage.References.Add(reference);
        }

        // With HTML, the plain text goes along as the alternative (multipart/alternative)
        var body = new BodyBuilder
        {
            TextBody = message.BodyText,
            HtmlBody = message.BodyHtml is { } html ? MailHtml.ToDocument(html) : null,
        };
        foreach (var attachment in message.Attachments ?? [])
        {
            var contentType = string.IsNullOrWhiteSpace(attachment.ContentType)
                ? MimeTypes.GetMimeType(attachment.FileName)
                : attachment.ContentType;
            body.Attachments.Add(attachment.FileName, attachment.Content, ContentType.Parse(contentType));
        }

        mimeMessage.Body = body.ToMessageBody();
        return mimeMessage;
    }

    private static List<EmailAddress> ToEmailAddresses(InternetAddressList addresses)
    {
        var result = new List<EmailAddress>();
        foreach (var mailbox in addresses.Mailboxes)
        {
            if (EmailAddress.TryCreate(mailbox.Address, mailbox.Name, out var address))
            {
                result.Add(address);
            }
        }

        return result;
    }

    private static MailboxAddress ToMailboxAddress(EmailAddress address)
    {
        return new MailboxAddress(address.DisplayName, address.Address);
    }

    private static string ExtractPreviewText(MimeMessage message)
    {
        string rawText;

        if (!string.IsNullOrWhiteSpace(message.TextBody))
        {
            rawText = message.TextBody;
        }
        else if (!string.IsNullOrWhiteSpace(message.HtmlBody))
        {
            rawText = Regex.Replace(message.HtmlBody, "<.*?>", string.Empty);
            rawText = WebUtility.HtmlDecode(rawText);
        }
        else
        {
            return string.Empty;
        }

        // Normalize whitespace: replace newlines, tabs, multiple spaces with single space
        rawText = Regex.Replace(rawText, @"\s+", " ").Trim();

        if (rawText.Length <= MaxPreviewLength)
            return rawText;

        // Cut at word boundary if possible
        var preview = rawText.Substring(0, MaxPreviewLength);
        var lastSpace = preview.LastIndexOf(' ');
        if (lastSpace > MaxPreviewLength - 20)
        {
            preview = preview.Substring(0, lastSpace);
        }

        return preview + "...";
    }
}

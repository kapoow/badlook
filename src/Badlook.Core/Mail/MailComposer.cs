using System.Globalization;
using System.Net;
using System.Text;

namespace Badlook.Core.Mail;

/// <summary>
/// Editable compose form contents. Recipients are address-list strings as typed by the user.
/// <see cref="BodyHtml"/> is the editor's HTML, with <see cref="Body"/> as its plain-text version;
/// without it the body is plain text only.
/// </summary>
public sealed record ComposeDraft(
    string To,
    string Cc,
    string Subject,
    string Body,
    string? InReplyTo = null,
    IReadOnlyList<string>? References = null,
    string? BodyHtml = null)
{
    public static ComposeDraft Empty { get; } = new(string.Empty, string.Empty, string.Empty, string.Empty);
}

/// <summary>
/// Builds reply and forward drafts from stored messages, in HTML (keeping the original's formatting)
/// and as plain text.
/// </summary>
public static class MailComposer
{
    public static ComposeDraft CreateReply(MailMessage original, EmailAddress self, bool replyAll)
    {
        var isOwnMessage = original.From.Equals(self);

        // Replying to something we sent goes back to its recipients, not to ourselves
        IReadOnlyList<EmailAddress> to = isOwnMessage && original.To is { Count: > 0 }
            ? original.To
            : original.ReplyTo is { Count: > 0 } ? original.ReplyTo
            : original.From.IsUnknownSender ? [] : [original.From];

        var cc = new List<EmailAddress>();
        if (replyAll && to.Count > 0)
        {
            var others = isOwnMessage
                ? original.Cc ?? []
                : (original.To ?? []).Concat(original.Cc ?? []);

            cc.AddRange(others
                .Where(address => !address.Equals(self) && !to.Contains(address))
                .Distinct());
        }

        var references = (original.References ?? []).ToList();
        if (!string.IsNullOrWhiteSpace(original.MessageId) && !references.Contains(original.MessageId))
        {
            references.Add(original.MessageId);
        }

        var attribution = $"On {FormatDate(original.Date)}, {original.From} wrote:";
        var body = new StringBuilder()
            .Append("\n\n")
            .Append(attribution).Append('\n')
            .Append(Quote(GetPlainTextBody(original)))
            .ToString();

        var bodyHtml = new StringBuilder()
            .Append(EmptyLinesHtml)
            .Append(Line(attribution))
            .Append("<blockquote type=\"cite\">").Append(GetHtmlBody(original)).Append("</blockquote>")
            .ToString();

        return new ComposeDraft(
            EmailAddressList.Format(to),
            EmailAddressList.Format(cc),
            AddPrefix("Re:", original.Subject),
            body,
            string.IsNullOrWhiteSpace(original.MessageId) ? null : original.MessageId,
            references,
            bodyHtml);
    }

    public static ComposeDraft CreateForward(MailMessage original)
    {
        var header = new List<string>
        {
            "---------- Forwarded message ----------",
            $"From: {original.From}",
            $"Date: {FormatDate(original.Date)}",
            $"Subject: {original.Subject}",
        };

        if (original.To is { Count: > 0 })
        {
            header.Add($"To: {EmailAddressList.Format(original.To)}");
        }

        if (original.Cc is { Count: > 0 })
        {
            header.Add($"Cc: {EmailAddressList.Format(original.Cc)}");
        }

        var body = new StringBuilder("\n\n");
        header.ForEach(line => body.Append(line).Append('\n'));
        body.Append('\n').Append(GetPlainTextBody(original));

        var bodyHtml = new StringBuilder(EmptyLinesHtml);
        header.ForEach(line => bodyHtml.Append(Line(line)));
        bodyHtml.Append("<div><br></div><div>").Append(GetHtmlBody(original)).Append("</div>");

        return new ComposeDraft(
            string.Empty,
            string.Empty,
            AddPrefix("Fwd:", original.Subject),
            body.ToString(),
            BodyHtml: bodyHtml.ToString());
    }

    public static string GetPlainTextBody(MailMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.BodyText))
            return message.BodyText.Replace("\r\n", "\n");

        if (!string.IsNullOrWhiteSpace(message.BodyHtml))
            return MailHtml.ToText(message.BodyHtml);

        return message.PreviewText;
    }

    /// <summary>
    /// The message as HTML for quoting: its own HTML when it has one, otherwise its text.
    /// </summary>
    public static string GetHtmlBody(MailMessage message)
    {
        return string.IsNullOrWhiteSpace(message.BodyHtml)
            ? MailHtml.FromText(GetPlainTextBody(message))
            : RemoteContent.PrepareForQuote(MailHtml.ExtractBody(message.BodyHtml));
    }

    // Room to write above a quoted message, where the cursor starts
    private const string EmptyLinesHtml = "<div><br></div><div><br></div>";

    private static string Line(string text) => $"<div>{WebUtility.HtmlEncode(text)}</div>";

    private static string AddPrefix(string prefix, string subject)
    {
        var trimmed = subject.Trim();
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return trimmed;

        // Also treat the common short/localized forms as already prefixed
        if (prefix == "Re:" && (trimmed.StartsWith("Sv:", StringComparison.OrdinalIgnoreCase) ||
                                trimmed.StartsWith("Aw:", StringComparison.OrdinalIgnoreCase)))
            return trimmed;
        if (prefix == "Fwd:" && trimmed.StartsWith("Fw:", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        return $"{prefix} {trimmed}";
    }

    private static string Quote(string text)
    {
        var lines = text.TrimEnd().Split('\n');
        return string.Join("\n", lines.Select(line => line.Length == 0 || line.StartsWith('>') ? ">" + line : "> " + line)) + "\n";
    }

    private static string FormatDate(DateTimeOffset date)
    {
        return date.ToLocalTime().ToString("ddd, MMM d, yyyy 'at' HH:mm", CultureInfo.InvariantCulture);
    }
}

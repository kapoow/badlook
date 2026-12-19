using System.Text.RegularExpressions;

namespace Badlook.Core.Mail;

/// <summary>
/// How to leave the mailing list a message came from, read from its <c>List-Unsubscribe</c> (RFC 2369) and
/// <c>List-Unsubscribe-Post</c> (RFC 8058) headers.
/// </summary>
/// <param name="OneClickUrl">An https address that unsubscribes with a single POST, no page to visit.</param>
/// <param name="WebUrl">An http(s) page where the reader unsubscribes themselves.</param>
/// <param name="Mailto">A <c>mailto:</c> address that unsubscribes when mailed.</param>
public sealed partial record MailingList(Uri? OneClickUrl, Uri? WebUrl, Uri? Mailto)
{
    /// <summary>The form body RFC 8058 asks a one-click unsubscribe to POST.</summary>
    public const string OneClickPostBody = "List-Unsubscribe=One-Click";

    public bool IsOneClick => OneClickUrl != null;

    /// <summary>
    /// The list a message belongs to, or null when its headers offer no usable way out. Only the first
    /// address of each kind counts, as the headers list them in the sender's order of preference.
    /// </summary>
    public static MailingList? Parse(string? listUnsubscribe, string? listUnsubscribePost)
    {
        if (string.IsNullOrWhiteSpace(listUnsubscribe))
            return null;

        Uri? web = null;
        Uri? mailto = null;
        foreach (Match match in AngleBracketsRegex().Matches(listUnsubscribe))
        {
            // Folded headers can leave whitespace inside the brackets (RFC 2369 lets senders break long addresses)
            var text = WhitespaceRegex().Replace(match.Groups[1].Value, "");
            if (!RemoteContent.MayOpenLink(text) || !Uri.TryCreate(text, UriKind.Absolute, out var uri))
                continue;

            if (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                web ??= uri;
            else if (uri.Scheme == Uri.UriSchemeMailto && !string.IsNullOrEmpty(uri.UserInfo + uri.Host))
                mailto ??= uri;
        }

        if (web == null && mailto == null)
            return null;

        // RFC 8058: one-click needs this exact Post header and an https address
        var oneClick = web is { Scheme: "https" }
                       && string.Equals(listUnsubscribePost?.Trim(), OneClickPostBody, StringComparison.OrdinalIgnoreCase)
            ? web
            : null;

        return new MailingList(oneClick, web, mailto);
    }

    /// <summary>
    /// The unsubscribe mail as a draft for the reader to send: the address, and the subject and body the list asks
    /// for (<c>mailto:list@example.com?subject=unsubscribe</c>). A plain "unsubscribe" subject when none is given.
    /// </summary>
    public ComposeDraft? CreateMailtoDraft()
    {
        if (Mailto == null)
            return null;

        var to = Uri.UnescapeDataString($"{Mailto.UserInfo}@{Mailto.Host}");
        var fields = Mailto.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .GroupBy(pair => pair[0].ToLowerInvariant())
            .ToDictionary(group => group.Key, group => Unescape(group.First().ElementAtOrDefault(1)));

        var subject = fields.GetValueOrDefault("subject");
        return new ComposeDraft(
            to,
            string.Empty,
            string.IsNullOrWhiteSpace(subject) ? "unsubscribe" : subject,
            fields.GetValueOrDefault("body") ?? string.Empty);
    }

    // RFC 6068: only percent-escapes; a '+' is a plus sign in mailto, not a space
    private static string Unescape(string? value) => Uri.UnescapeDataString(value ?? string.Empty);

    [GeneratedRegex("<([^>]*)>")]
    private static partial Regex AngleBracketsRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}

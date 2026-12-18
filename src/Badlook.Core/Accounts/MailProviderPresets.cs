namespace Badlook.Core.Accounts;

/// <summary>
/// Server settings for a mail provider. Ports use implicit TLS (993/465), which every preset supports.
/// </summary>
/// <param name="Note">Something to know when setting the account up, e.g. that an app password is needed.</param>
public sealed record MailProviderPreset(
    string Key,
    string Name,
    string ImapHost,
    int ImapPort,
    string SmtpHost,
    int SmtpPort,
    string? Note = null);

public static class MailProviderPresets
{
    public static MailProviderPreset Loopia { get; } = new(
        "loopia", "Loopia (web hotel)", "mailcluster.loopia.se", 993, "mailcluster.loopia.se", 465);

    public static MailProviderPreset Gmail { get; } = new(
        "gmail", "Gmail", "imap.gmail.com", 993, "smtp.gmail.com", 465,
        "Gmail needs an app password: Google account > Security > 2-Step Verification > App passwords.");

    /// <summary>
    /// Microsoft (Outlook.com, Microsoft 365) is not offered: it only allows OAuth sign-in for IMAP/SMTP.
    /// </summary>
    public static IReadOnlyList<MailProviderPreset> All { get; } = [Loopia, Gmail];

    /// <summary>
    /// The preset for an address at a provider's own domain, or null for a custom domain.
    /// </summary>
    public static MailProviderPreset? ForAddress(string address)
    {
        var domain = Domain(address);
        return domain is "gmail.com" or "googlemail.com" ? Gmail : null;
    }

    /// <summary>
    /// A first guess for a custom domain: imap./smtp. in front of the domain.
    /// </summary>
    public static MailProviderPreset GuessForDomain(string address)
    {
        var domain = Domain(address);
        return string.IsNullOrEmpty(domain)
            ? new MailProviderPreset("other", "Other", string.Empty, 993, string.Empty, 465)
            : new MailProviderPreset("other", "Other", $"imap.{domain}", 993, $"smtp.{domain}", 465);
    }

    private static string Domain(string address)
    {
        var at = address.LastIndexOf('@');
        return at < 0 ? string.Empty : address[(at + 1)..].Trim().ToLowerInvariant();
    }
}

using System;
using System.Collections.Generic;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Sync;

namespace Badlook.UI.Services;

/// <summary>
/// Reads accounts from the old .env setup, for the one-time import into the app:
/// BADLOOK_ACCOUNT_* (first account), BADLOOK_ACCOUNT_2_*, ... and passwords in
/// BADLOOK_{EMAIL}_USERNAME / _PASSWORD (user@gmail.com -> BADLOOK_USER_GMAIL_COM_PASSWORD).
/// </summary>
public static class EnvironmentAccountReader
{
    private const int MaxAccounts = 9;

    public static IReadOnlyList<AccountImport> Read()
    {
        var imports = new List<AccountImport>();
        for (var number = 1; number <= MaxAccounts; number++)
        {
            var prefix = number == 1 ? "BADLOOK_ACCOUNT_" : $"BADLOOK_ACCOUNT_{number}_";
            if (ReadAccount(prefix) is { } account)
            {
                imports.Add(new AccountImport(account, ReadCredentials(account)));
            }
        }

        return imports;
    }

    private static MailAccount? ReadAccount(string prefix)
    {
        var accountEmail = Environment.GetEnvironmentVariable(prefix + "EMAIL");
        var accountName = Environment.GetEnvironmentVariable(prefix + "NAME");
        var imapHost = Environment.GetEnvironmentVariable(prefix + "IMAP_HOST");
        var smtpHost = Environment.GetEnvironmentVariable(prefix + "SMTP_HOST");

        if (string.IsNullOrWhiteSpace(accountEmail) || string.IsNullOrWhiteSpace(imapHost))
            return null;

        if (!EmailAddress.TryCreate(accountEmail, null, out var emailAddress))
        {
            Console.WriteLine($"Ignoring {prefix}EMAIL: '{accountEmail}' is not a valid email address");
            return null;
        }

        var imapPort = int.TryParse(Environment.GetEnvironmentVariable(prefix + "IMAP_PORT"), out var iPort) ? iPort : 993;
        var smtpPort = int.TryParse(Environment.GetEnvironmentVariable(prefix + "SMTP_PORT"), out var sPort) ? sPort : 465;

        return new MailAccount(
            Guid.NewGuid(),
            string.IsNullOrWhiteSpace(accountName) ? accountEmail.Trim() : accountName.Trim(),
            emailAddress,
            imapHost.Trim(),
            imapPort,
            // Implicit TLS on the standard TLS ports, STARTTLS on the others (143, 587)
            imapPort == 993,
            string.IsNullOrWhiteSpace(smtpHost) ? imapHost.Trim().Replace("imap.", "smtp.") : smtpHost.Trim(),
            smtpPort,
            smtpPort == 465);
    }

    private static AccountCredentials? ReadCredentials(MailAccount account)
    {
        var prefix = $"BADLOOK_{account.EmailAddress.Address.Replace("@", "_").Replace(".", "_").ToUpperInvariant()}";
        var username = Environment.GetEnvironmentVariable($"{prefix}_USERNAME");
        var password = Environment.GetEnvironmentVariable($"{prefix}_PASSWORD");

        return string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password)
            ? null
            : new AccountCredentials(username, password);
    }
}

using Badlook.Core.Accounts;

namespace Badlook.Core.Settings;

public static class NewMessageSender
{
    /// <summary>
    /// Picks the account a new (not reply/forward) message starts from.
    /// In an account's folder that is always the folder's account. In All inboxes it follows
    /// <see cref="AppSettings.NewMessageSender"/>, falling back to the last used account and then
    /// the first one. Returns null when the user should choose (Ask) or there are no accounts.
    /// </summary>
    /// <param name="folderAccountId">The account of the open folder, or null in All inboxes.</param>
    /// <param name="selectedMessageAccountId">The account of the selected message, if any.</param>
    public static Guid? Choose(
        AppSettings settings,
        IReadOnlyList<MailAccount> accounts,
        Guid? folderAccountId,
        Guid? selectedMessageAccountId)
    {
        if (folderAccountId is { } folderAccount && accounts.Any(account => account.Id == folderAccount))
            return folderAccount;

        if (settings.NewMessageSender == NewMessageSenderMode.Ask)
            return null;

        var preferred = settings.NewMessageSender switch
        {
            NewMessageSenderMode.SelectedMessage => accounts.FirstOrDefault(account => account.Id == selectedMessageAccountId),
            NewMessageSenderMode.FixedAccount => FindByAddress(accounts, settings.NewMessageSenderAddress),
            _ => null,
        };

        return (preferred
                ?? FindByAddress(accounts, settings.LastSentFromAddress)
                ?? accounts.FirstOrDefault())?.Id;
    }

    private static MailAccount? FindByAddress(IReadOnlyList<MailAccount> accounts, string? address)
    {
        return string.IsNullOrWhiteSpace(address)
            ? null
            : accounts.FirstOrDefault(account => account.EmailAddress.Address.Equals(address.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}

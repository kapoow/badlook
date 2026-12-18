namespace Badlook.Core.Settings;

/// <summary>
/// App-wide user preferences. Kept outside the mail database, so deleting the local cache
/// does not reset them. Accounts are referred to by email address, which survives a rebuilt
/// database, unlike account ids.
/// </summary>
public sealed record AppSettings
{
    public const int DefaultSyncIntervalMinutes = 5;

    /// <summary>
    /// Which account a new message in All inboxes starts from.
    /// Inside an account's own folders a new message always uses that account.
    /// </summary>
    public NewMessageSenderMode NewMessageSender { get; init; } = NewMessageSenderMode.SelectedMessage;

    /// <summary>
    /// The account used with <see cref="NewMessageSenderMode.FixedAccount"/>.
    /// </summary>
    public string? NewMessageSenderAddress { get; init; }

    /// <summary>
    /// Minutes between automatic syncs while the app is open; 0 means only on request.
    /// </summary>
    public int SyncIntervalMinutes { get; init; } = DefaultSyncIntervalMinutes;

    /// <summary>
    /// Remembered by the app, not set by the user: the account the last message was sent from.
    /// </summary>
    public string? LastSentFromAddress { get; init; }

    /// <summary>
    /// Remembered by the app: accounts from .env were moved into the app once, so .env is no longer read for them.
    /// </summary>
    public bool EnvironmentAccountsImported { get; init; }

    public TimeSpan? SyncInterval => SyncIntervalMinutes > 0 ? TimeSpan.FromMinutes(SyncIntervalMinutes) : null;
}

public enum NewMessageSenderMode
{
    /// <summary>The account of the message selected in the list.</summary>
    SelectedMessage,

    /// <summary>The account the last message was sent from.</summary>
    LastUsed,

    /// <summary>Always the same account (<see cref="AppSettings.NewMessageSenderAddress"/>).</summary>
    FixedAccount,

    /// <summary>No account preselected; the sender has to be chosen before sending.</summary>
    Ask,
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Badlook.Core.Accounts;
using Badlook.Core.Settings;
using Badlook.Credentials;
using System.IO;
using Badlook.Mail;
using Badlook.Mail.Imap;
using Badlook.Mail.Smtp;
using Badlook.Storage.Database;
using Badlook.Storage.Settings;
using Badlook.Sync;
using Badlook.UI.ViewModels;

namespace Badlook.UI.Services;

public sealed class ApplicationBootstrapper
{
    private readonly string _databasePath;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ICredentialStore _credentialStore;
    private readonly bool _syncOnStartup;

    /// <param name="settingsStore">Where user settings live; the JSON file in the user's config directory by default.</param>
    /// <param name="credentialStore">Where passwords live; the operating system's credential store by default.</param>
    public ApplicationBootstrapper(
        string databasePath,
        IAppSettingsStore? settingsStore = null,
        ICredentialStore? credentialStore = null,
        bool syncOnStartup = false)
    {
        _databasePath = databasePath;
        _settingsStore = settingsStore ?? new JsonAppSettingsStore(JsonAppSettingsStore.GetDefaultSettingsPath());
        _credentialStore = credentialStore ?? SystemCredentialStore.ForCurrentPlatform();
        _syncOnStartup = syncOnStartup;
    }

    public async Task<MainWindowData> LoadMainWindowDataAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        WarnAboutMovedEnvironmentSettings();
        OpenedAttachments.Clean(_databasePath);

        var database = new LocalMailDatabase(_databasePath);
        await database.InitializeAsync(cancellationToken).ConfigureAwait(false);

#if DEBUG
        var certificatePolicy = CertificatePolicyFromEnvironment();
#else
        var certificatePolicy = ServerCertificatePolicy.Default;
#endif
        var connector = new ImapMailServerConnector(certificatePolicy);
        var sender = new SmtpMailSender(certificatePolicy);
        var credentialStore = _credentialStore;
        var accountSetup = new AccountSetupService(database.Accounts, credentialStore, connector, sender);
#if DEBUG
        settings = await ImportEnvironmentAccountsOnceAsync(accountSetup, settings, cancellationToken).ConfigureAwait(false);
#endif

        var flagService = new MailFlagService(
            database.Accounts,
            database.Folders,
            database.Messages,
            database.PendingFlagChanges,
            connector,
            credentialStore);
        var attachmentService = new MailAttachmentService(
            database.Accounts,
            database.Folders,
            database.Messages,
            database.Attachments,
            connector,
            credentialStore);
        var draftService = new MailDraftService(
            database.Accounts,
            database.Folders,
            database.Messages,
            database.Drafts,
            connector,
            credentialStore,
            attachmentService);
        var moveService = new MailMoveService(
            database.Accounts,
            database.Folders,
            database.Messages,
            database.PendingMoves,
            connector,
            credentialStore);
        var syncService = new MailSyncService(
            database.Accounts,
            database.Folders,
            database.Messages,
            connector,
            credentialStore,
            flagService,
            draftService,
            attachmentService,
            moveService);
        var sendService = new MailSendService(
            database.Accounts,
            database.Folders,
            sender,
            connector,
            credentialStore);

        // Syncing happens in the background once the window shows local mail
        var syncWorker = new BackgroundSyncWorker(syncService, settings.SyncInterval);

        return MainWindowData.Create(
            database.Accounts,
            database.Folders,
            database.Messages,
            syncWorker,
            flagService,
            sendService,
            draftService,
            attachmentService,
            moveService,
            accountSetup,
            _settingsStore,
            settings,
            _syncOnStartup || ShouldSyncFromEnvironment());
    }

    /// <summary>
    /// Accounts used to be configured in .env. The first start of this version moves them (and their
    /// passwords, into the credential store) into the app; after that .env is not read for accounts.
    /// If a password can't be stored (no keyring), it is tried again on the next start.
    /// </summary>
    private async Task<AppSettings> ImportEnvironmentAccountsOnceAsync(
        AccountSetupService accountSetup,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        // A separate data directory (test profile) must not pick up the real accounts from .env
        if (settings.EnvironmentAccountsImported || AppDataPaths.DataDirectory != null)
            return settings;

        var imports = EnvironmentAccountReader.Read();
        if (imports.Count > 0)
        {
            Console.WriteLine($"Importing {imports.Count} account(s) from .env");
        }

        if (!await accountSetup.ImportAsync(imports, cancellationToken).ConfigureAwait(false))
            return settings;

        settings = settings with { EnvironmentAccountsImported = true };
        try
        {
            await _settingsStore.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not remember that .env accounts were imported: {ex.GetType().Name}");
        }

        return settings;
    }

    private static void WarnAboutMovedEnvironmentSettings()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BADLOOK_SYNC_INTERVAL_MINUTES")))
        {
            Console.WriteLine("BADLOOK_SYNC_INTERVAL_MINUTES is no longer used; set the sync interval in Settings instead");
        }
    }

    /// <summary>
    /// BADLOOK_DEV_TRUSTED_CERT: a PEM certificate to trust besides the normal ones, for the local
    /// test mail server (tools/testmail). Only that exact certificate is accepted.
    /// </summary>
    private static ServerCertificatePolicy CertificatePolicyFromEnvironment()
    {
        var path = Environment.GetEnvironmentVariable("BADLOOK_DEV_TRUSTED_CERT");
        if (string.IsNullOrWhiteSpace(path))
            return ServerCertificatePolicy.Default;

        try
        {
            var policy = ServerCertificatePolicy.AlsoTrusting(path);
            Console.WriteLine($"Dev: also trusting the server certificate in {path}");
            return policy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            Console.WriteLine($"Dev: could not read BADLOOK_DEV_TRUSTED_CERT ({path}): {ex.GetType().Name}");
            return ServerCertificatePolicy.Default;
        }
    }

    private static bool ShouldSyncFromEnvironment()
    {
        var syncOnStartup = Environment.GetEnvironmentVariable("BADLOOK_SYNC_ON_STARTUP");
        return !string.IsNullOrWhiteSpace(syncOnStartup) &&
               (syncOnStartup.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                syncOnStartup.Equals("1"));
    }
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Sync;
using CommunityToolkit.Mvvm.Input;

namespace Badlook.UI.ViewModels;

/// <summary>
/// The add/edit account dialog. Picking a provider fills in the server settings; saving tests the
/// connection first and only offers "Save anyway" when that fails.
/// </summary>
public sealed class AccountEditorViewModel : ViewModelBase
{
    private const string OtherProviderKey = "other";

    private readonly AccountSetupService _service;
    private readonly FolderRoleService? _folderRoles;
    private readonly MailAccount? _existing;
    private AccountCredentials? _storedCredentials;
    private string _displayName;
    private string _emailAddress;
    private string _password = string.Empty;
    private string _username;
    private ProviderOption _selectedProvider;
    private string _imapHost;
    private string _imapPort;
    private SecurityOption _imapSecurity;
    private string _smtpHost;
    private string _smtpPort;
    private SecurityOption _smtpSecurity;
    private bool _showServerSettings;
    private bool _isBusy;
    private readonly CancellationTokenSource _lifetime = new();
    public bool CanCancel { get; private set; } = true;

    internal void Cancel() => _lifetime.Cancel();

    private string? _imapResult;
    private string? _smtpResult;
    private bool _imapOk;
    private bool _smtpOk;
    private string? _error;
    private bool _offerSaveAnyway;
    private bool _usernameFollowsEmail;
    private bool _applyingPreset;

    /// <param name="existing">The account to edit, or null to add one.</param>
    /// <param name="folderRoles">For choosing the account's special folders; null hides that section.</param>
    public AccountEditorViewModel(AccountSetupService service, MailAccount? existing, FolderRoleService? folderRoles = null)
    {
        _service = service;
        _folderRoles = folderRoles;
        _existing = existing;

        SecurityOptions = [new(true, "SSL/TLS"), new(false, "STARTTLS")];
        Providers =
        [
            .. MailProviderPresets.All.Select(preset => new ProviderOption(preset.Key, preset.Name, preset)),
            new ProviderOption(OtherProviderKey, "Other (enter servers)", null),
        ];

        if (existing == null)
        {
            _displayName = string.Empty;
            _emailAddress = string.Empty;
            _username = string.Empty;
            _usernameFollowsEmail = true;
            _selectedProvider = Providers[0];
            _imapHost = _smtpHost = string.Empty;
            _imapPort = _smtpPort = string.Empty;
            _imapSecurity = _smtpSecurity = SecurityOptions[0];
            ApplyPreset(Providers[0]);
        }
        else
        {
            _displayName = existing.DisplayName;
            _emailAddress = existing.EmailAddress.Address;
            _username = existing.EmailAddress.Address;
            _usernameFollowsEmail = true;
            _imapHost = existing.ImapHost;
            _imapPort = existing.ImapPort.ToString();
            _imapSecurity = SecurityOptions.First(option => option.UseSsl == existing.ImapUseSsl);
            _smtpHost = existing.SmtpHost;
            _smtpPort = existing.SmtpPort.ToString();
            _smtpSecurity = SecurityOptions.First(option => option.UseSsl == existing.SmtpUseSsl);
            _selectedProvider = Providers.FirstOrDefault(option => option.Preset is { } preset &&
                                                                    preset.ImapHost == existing.ImapHost &&
                                                                    preset.SmtpHost == existing.SmtpHost)
                                ?? Providers[^1];
            _showServerSettings = _selectedProvider.Preset == null;
        }

        TestCommand = new AsyncRelayCommand(TestAsync, () => !IsBusy);
        ToggleServerSettingsCommand = new RelayCommand(() => ShowServerSettings = !ShowServerSettings);
    }

    public bool IsNew => _existing == null;

    public string Title => IsNew ? "Add account" : "Edit account";

    public string PasswordPlaceholder => IsNew ? "Password" : "Leave empty to keep the saved password";

    public IReadOnlyList<ProviderOption> Providers { get; }

    public IReadOnlyList<SecurityOption> SecurityOptions { get; }

    public ICommand TestCommand { get; }

    /// <summary>
    /// Which folder is Sent, Trash, ...; shown once the account's folders are known (after a sync).
    /// </summary>
    public ObservableCollection<FolderRoleRowViewModel> FolderRoleRows { get; } = [];

    public bool HasFolderRoles => FolderRoleRows.Count > 0;

    public ICommand ToggleServerSettingsCommand { get; }

    public string DisplayName
    {
        get => _displayName;
        set => SetField(ref _displayName, value);
    }

    public string EmailAddress
    {
        get => _emailAddress;
        set
        {
            if (!SetField(ref _emailAddress, value))
                return;

            if (_usernameFollowsEmail)
            {
                _username = value.Trim();
                OnPropertyChanged(nameof(Username));
                OnPropertyChanged(nameof(MailboxChangeNotice));
                OnPropertyChanged(nameof(HasMailboxChangeNotice));
            }

            // Gmail addresses get the Gmail settings; a custom domain keeps the chosen provider
            if (MailProviderPresets.ForAddress(value) is { } preset)
            {
                SelectedProvider = Providers.First(option => option.Preset == preset);
            }
            else if (SelectedProvider.Preset == null)
            {
                ApplyPreset(SelectedProvider);
            }
        }
    }

    public string Password
    {
        get => _password;
        set => SetField(ref _password, value);
    }

    /// <summary>
    /// Usually the email address; follows it until the user changes it.
    /// </summary>
    public string Username
    {
        get => _username;
        set
        {
            if (SetField(ref _username, value))
            {
                _usernameFollowsEmail = string.Equals(value.Trim(), EmailAddress.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public ProviderOption SelectedProvider
    {
        get => _selectedProvider;
        set
        {
            if (value is null || !SetField(ref _selectedProvider, value))
                return;

            ApplyPreset(value);
            OnPropertyChanged(nameof(ProviderNote));
            OnPropertyChanged(nameof(HasProviderNote));
            if (value.Preset == null)
            {
                ShowServerSettings = true;
            }
        }
    }

    public string? ProviderNote => SelectedProvider.Preset?.Note;

    /// <summary>
    /// Set when the edit may point the account at another mailbox: another incoming server, or another
    /// login saved with a new password (see <see cref="AccountSetupService.SaveAsync"/>).
    /// </summary>
    public string? MailboxChangeNotice
    {
        get
        {
            if (_existing == null)
                return null;

            var username = string.IsNullOrWhiteSpace(Username) ? EmailAddress.Trim() : Username.Trim();
            var serverChanged = !string.Equals(_existing.ImapHost.Trim(), ImapHost.Trim(), StringComparison.OrdinalIgnoreCase);
            var loginChanged = _storedCredentials is { } stored
                ? !string.Equals(stored.Username.Trim(), username, StringComparison.OrdinalIgnoreCase)
                : !string.IsNullOrEmpty(Password);
            return serverChanged || loginChanged
                ? "This may be another mailbox. Saving removes the mail downloaded for the current one, and changes "
                  + "not yet on its server, from this computer. Drafts stay. The server itself is not changed."
                : null;
        }
    }

    public bool HasMailboxChangeNotice => MailboxChangeNotice != null;

    public bool HasProviderNote => ProviderNote != null;

    public bool ShowServerSettings
    {
        get => _showServerSettings;
        set
        {
            if (SetProperty(ref _showServerSettings, value))
            {
                OnPropertyChanged(nameof(ServerSettingsToggleText));
            }
        }
    }

    public string ServerSettingsToggleText => ShowServerSettings ? "Hide server settings" : "Server settings";

    public string ImapHost
    {
        get => _imapHost;
        set => SetServerField(ref _imapHost, value);
    }

    public string ImapPort
    {
        get => _imapPort;
        set => SetServerField(ref _imapPort, value);
    }

    public SecurityOption ImapSecurity
    {
        get => _imapSecurity;
        set
        {
            var previous = _imapSecurity;
            if (value is null || !SetServerField(ref _imapSecurity, value))
                return;

            // Follow the standard port for the security choice, unless a custom one was entered
            if (ImapPort == DefaultPort(previous, imap: true).ToString())
            {
                ImapPort = DefaultPort(value, imap: true).ToString();
            }
        }
    }

    public string SmtpHost
    {
        get => _smtpHost;
        set => SetServerField(ref _smtpHost, value);
    }

    public string SmtpPort
    {
        get => _smtpPort;
        set => SetServerField(ref _smtpPort, value);
    }

    public SecurityOption SmtpSecurity
    {
        get => _smtpSecurity;
        set
        {
            var previous = _smtpSecurity;
            if (value is null || !SetServerField(ref _smtpSecurity, value))
                return;

            if (SmtpPort == DefaultPort(previous, imap: false).ToString())
            {
                SmtpPort = DefaultPort(value, imap: false).ToString();
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsNotBusy));
                ((AsyncRelayCommand)TestCommand).NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsNotBusy => !IsBusy;

    public string? ImapResult
    {
        get => _imapResult;
        private set => SetProperty(ref _imapResult, value);
    }

    public string? SmtpResult
    {
        get => _smtpResult;
        private set => SetProperty(ref _smtpResult, value);
    }

    public bool ImapOk
    {
        get => _imapOk;
        private set => SetProperty(ref _imapOk, value);
    }

    public bool SmtpOk
    {
        get => _smtpOk;
        private set => SetProperty(ref _smtpOk, value);
    }

    public bool HasResults => ImapResult != null;

    public string? Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(Error);

    public string SaveButtonText => _offerSaveAnyway ? "Save anyway" : "Save";

    /// <summary>
    /// Loads what the dialog needs from the credential store (the saved username).
    /// </summary>
    public async Task LoadAsync()
    {
        if (_existing == null)
            return;

        if (_folderRoles is { } folderRoles)
        {
            var folders = await Task.Run(() => folderRoles.ListFoldersAsync(_existing.Id));
            if (folders.Count > 0)
            {
                foreach (var role in FolderRoles.Assignable)
                {
                    FolderRoleRows.Add(new FolderRoleRowViewModel(role, folders));
                }

                OnPropertyChanged(nameof(HasFolderRoles));
            }
        }

        try
        {
            _storedCredentials = await Task.Run(() => _service.GetCredentialsAsync(_existing));
            if (_storedCredentials != null)
            {
                Username = _storedCredentials.Username;
            }

            OnPropertyChanged(nameof(MailboxChangeNotice));
            OnPropertyChanged(nameof(HasMailboxChangeNotice));
        }
        catch (CredentialStoreUnavailableException ex)
        {
            Error = ex.Message;
        }
    }

    /// <summary>
    /// Tests and saves. Returns true when the account was saved and the dialog can close.
    /// </summary>
    public async Task<bool> SaveAsync()
    {
        if (_lifetime.IsCancellationRequested || IsBusy || !TryBuild(out var account, out var credentials))
            return false;

        IsBusy = true;
        try
        {
            if (!_offerSaveAnyway && credentials != null)
            {
                Error = null;
                if (!await RunTestAsync(account, credentials))
                {
                    _offerSaveAnyway = true;
                    OnPropertyChanged(nameof(SaveButtonText));
                    Error = "The connection test failed. Fix the settings, or save anyway (e.g. when offline).";
                    return false;
                }
            }

            // The test may have ignored cancellation. After this point wait for the durable result.
            if (_lifetime.IsCancellationRequested)
                return false;
            CanCancel = false;
            OnPropertyChanged(nameof(CanCancel));

            // A newly typed password, or the stored one under a new username, is saved as tested;
            // otherwise the stored login stays
            var newCredentials = !string.IsNullOrEmpty(Password) || credentials?.Username != _storedCredentials?.Username
                ? credentials
                : null;
            var otherMailbox = await Task.Run(() => _service.SaveAsync(account, newCredentials));

            // The role choices were for the old mailbox's folders, which are gone
            if (_folderRoles is { } folderRoles && !otherMailbox)
            {
                foreach (var row in FolderRoleRows.Where(row => row.IsChanged))
                {
                    await Task.Run(() => folderRoles.ChooseAsync(account.Id, row.Role, row.Selected.FolderId));
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or CredentialStoreUnavailableException)
        {
            Error = ex.Message;
            return false;
        }
        finally
        {
            CanCancel = true;
            OnPropertyChanged(nameof(CanCancel));
            IsBusy = false;
        }
    }

    private async Task TestAsync()
    {
        if (!TryBuild(out var account, out var credentials))
            return;

        if (credentials == null)
        {
            Error = "Enter the password to test the connection.";
            return;
        }

        IsBusy = true;
        try
        {
            Error = null;
            await RunTestAsync(account, credentials);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<bool> RunTestAsync(MailAccount account, AccountCredentials credentials)
    {
        ImapResult = "Connecting...";
        SmtpResult = "Connecting...";
        OnPropertyChanged(nameof(HasResults));

        ConnectionTestResult result;
        try
        {
            result = await Task.Run(() => _service.TestAsync(account, credentials, _lifetime.Token));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return false;
        }
        ImapOk = result.ImapError == null;
        SmtpOk = result.SmtpError == null;
        ImapResult = result.ImapError ?? "Connected";
        SmtpResult = result.SmtpError ?? "Connected";
        return result.Succeeded;
    }

    /// <summary>
    /// The account and credentials as entered, or false with <see cref="Error"/> set.
    /// Credentials are null when editing without a new password and none is stored.
    /// </summary>
    private bool TryBuild(out MailAccount account, out AccountCredentials? credentials)
    {
        account = null!;
        credentials = null;

        if (!Core.Mail.EmailAddress.TryCreate(EmailAddress, null, out var address))
            return Fail("Enter a valid email address.");

        if (IsNew && string.IsNullOrEmpty(Password))
            return Fail("Enter the account's password.");

        if (string.IsNullOrWhiteSpace(ImapHost) || string.IsNullOrWhiteSpace(SmtpHost))
        {
            ShowServerSettings = true;
            return Fail("Enter the incoming and outgoing servers.");
        }

        if (!TryPort(ImapPort, out var imapPort) || !TryPort(SmtpPort, out var smtpPort))
        {
            ShowServerSettings = true;
            return Fail("Ports are numbers from 1 to 65535.");
        }

        account = new MailAccount(
            _existing?.Id ?? Guid.NewGuid(),
            string.IsNullOrWhiteSpace(DisplayName) ? address.Address : DisplayName.Trim(),
            address,
            ImapHost.Trim(),
            imapPort,
            ImapSecurity.UseSsl,
            SmtpHost.Trim(),
            smtpPort,
            SmtpSecurity.UseSsl);

        var username = string.IsNullOrWhiteSpace(Username) ? address.Address : Username.Trim();
        if (_existing != null && !_existing.HasSameServers(account) && string.IsNullOrEmpty(Password))
            return Fail("Server settings changed. Verify both servers and re-enter your password.");

        credentials = !string.IsNullOrEmpty(Password)
            ? new AccountCredentials(username, Password)
            : _storedCredentials is { } stored ? stored with { Username = username } : null;
        return true;

        bool Fail(string message)
        {
            Error = message;
            return false;
        }
    }

    private static bool TryPort(string text, out int port)
    {
        return int.TryParse(text.Trim(), out port) && port is > 0 and <= 65535;
    }

    private static int DefaultPort(SecurityOption security, bool imap) =>
        (imap, security.UseSsl) switch
        {
            (true, true) => 993,
            (true, false) => 143,
            (false, true) => 465,
            (false, false) => 587,
        };

    private void ApplyPreset(ProviderOption provider)
    {
        var preset = provider.Preset ?? MailProviderPresets.GuessForDomain(EmailAddress);

        _applyingPreset = true;
        try
        {
            ImapHost = preset.ImapHost;
            ImapPort = preset.ImapPort.ToString();
            ImapSecurity = SecurityOptions[0];
            SmtpHost = preset.SmtpHost;
            SmtpPort = preset.SmtpPort.ToString();
            SmtpSecurity = SecurityOptions[0];
        }
        finally
        {
            _applyingPreset = false;
        }
    }

    /// <summary>
    /// Any edit makes earlier test results stale.
    /// </summary>
    private bool SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (!SetProperty(ref field, value, propertyName))
            return false;

        OnPropertyChanged(nameof(MailboxChangeNotice));
        OnPropertyChanged(nameof(HasMailboxChangeNotice));
        if (_offerSaveAnyway)
        {
            _offerSaveAnyway = false;
            OnPropertyChanged(nameof(SaveButtonText));
        }

        return true;
    }

    /// <summary>
    /// Editing a server by hand switches the provider to "Other".
    /// </summary>
    private bool SetServerField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (!SetField(ref field, value, propertyName))
            return false;

        if (_existing != null)
            Password = string.Empty;

        if (!_applyingPreset && SelectedProvider.Preset != null)
        {
            _selectedProvider = Providers[^1];
            OnPropertyChanged(nameof(SelectedProvider));
            OnPropertyChanged(nameof(ProviderNote));
            OnPropertyChanged(nameof(HasProviderNote));
        }

        return true;
    }
}

public sealed record ProviderOption(string Key, string Display, MailProviderPreset? Preset);

/// <param name="UseSsl">True: SSL/TLS from the start. False: STARTTLS.</param>
public sealed record SecurityOption(bool UseSsl, string Display);

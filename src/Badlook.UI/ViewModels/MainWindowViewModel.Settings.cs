using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Badlook.Core.Settings;

namespace Badlook.UI.ViewModels;

// User settings: the Settings page and values the app remembers
public partial class MainWindowViewModel
{
    public bool CanOpenSettings => _settingsStore != null;

    public SettingsViewModel CreateSettingsViewModel()
    {
        var accounts = _accounts
            .Select(account => new SenderAccountOption(
                account.EmailAddress.Address,
                $"{account.DisplayName} <{account.EmailAddress.Address}>",
                _accountBrushes.GetValueOrDefault(account.Id, Brushes.Transparent)))
            .ToList();

        return new SettingsViewModel(_settings, accounts, this);
    }

    /// <summary>
    /// Saves the page's changes and applies them right away.
    /// </summary>
    public async Task ApplySettingsAsync(SettingsViewModel edited)
    {
        var settings = edited.ApplyTo(_settings);
        var intervalChanged = settings.SyncIntervalMinutes != _settings.SyncIntervalMinutes;

        var saved = await SaveSettingsAsync(settings);

        if (intervalChanged)
        {
            _syncWorker?.ChangeInterval(settings.SyncInterval);
        }

        StatusText = saved ? "Settings saved" : "Settings apply until Badlook closes; saving them failed";
    }

    private async Task RememberLastSentFromAsync(string address)
    {
        if (string.Equals(_settings.LastSentFromAddress, address, StringComparison.OrdinalIgnoreCase))
            return;

        await SaveSettingsAsync(_settings with { LastSentFromAddress = address });
    }

    private async Task<bool> SaveSettingsAsync(AppSettings settings)
    {
        // Keep using the new values for this session even if writing the file fails
        _settings = settings;

        var store = _settingsStore;
        if (store == null)
            return false;

        try
        {
            await Task.Run(() => store.SaveAsync(settings));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to save settings: {ex.GetType().Name}");
            return false;
        }
    }
}

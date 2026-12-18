namespace Badlook.Core.Settings;

public interface IAppSettingsStore
{
    /// <summary>
    /// Loads the saved settings, or defaults when nothing is saved yet or the saved file is unreadable.
    /// </summary>
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}

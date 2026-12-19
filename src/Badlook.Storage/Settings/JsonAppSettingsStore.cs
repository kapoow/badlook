using System.Text.Json;
using System.Text.Json.Serialization;
using Badlook.Core.Settings;

namespace Badlook.Storage.Settings;

/// <summary>
/// Stores <see cref="AppSettings"/> as a readable JSON file in the user's config directory
/// (~/.config/Badlook on Linux, %APPDATA%\Badlook on Windows), separate from the mail cache.
/// </summary>
public sealed class JsonAppSettingsStore : IAppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly SemaphoreSlim _fileLock = new(1, 1);

    public JsonAppSettingsStore(string settingsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        SettingsPath = settingsPath;
    }

    public string SettingsPath { get; }

    public static string GetDefaultSettingsPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var baseDirectory = string.IsNullOrWhiteSpace(appData)
            ? AppContext.BaseDirectory
            : appData;

        return Path.Combine(baseDirectory, "Badlook", "settings.json");
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(SettingsPath))
                return new AppSettings();

            await using var stream = File.OpenRead(SettingsPath);
            var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
            return Sanitize(settings ?? new AppSettings());
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A broken file must not stop the app from starting; the next save replaces it
            Console.WriteLine($"Could not read settings from disk, using defaults: {ex.GetType().Name}");
            return new AppSettings();
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                if (OperatingSystem.IsWindows())
                    Directory.CreateDirectory(directory);
                else
                    Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            // Write next to the real file and swap it in, so a crash never leaves half a file
            var tempPath = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var stream = new FileStream(tempPath, options);
            try
            {
                await using (stream)
                    await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, SettingsPath, overwrite: true);
            }
            catch
            {
                try { File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private static AppSettings Sanitize(AppSettings settings)
    {
        if (settings.SyncIntervalMinutes < 0)
        {
            settings = settings with { SyncIntervalMinutes = AppSettings.DefaultSyncIntervalMinutes };
        }

        if (!Enum.IsDefined(settings.NewMessageSender))
        {
            settings = settings with { NewMessageSender = NewMessageSenderMode.SelectedMessage };
        }

        return settings;
    }
}

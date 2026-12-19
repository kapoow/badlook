using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core.Plugins;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Badlook.Storage.Settings;
using Badlook.UI.Services;
using Badlook.UI.ViewModels;
using Badlook.UI.Views;

namespace Badlook.UI;

public partial class App : Application
{
    internal OmarchyTheme? Theme { get; private set; }
    internal event Action? ThemeChanged;

    internal void SetTheme(OmarchyTheme theme)
    {
        if (Theme == null)
        {
            var buttons = new Uri("avares://Badlook.UI/OmarchyButtons.axaml");
            Styles.Add(new StyleInclude(buttons) { Source = buttons });
        }

        Theme = theme;
        theme.Apply(this);
        ThemeChanged?.Invoke();
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        OmarchyTheme.Follow(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = new MainWindowViewModel();

            var mainWindow = new MainWindow
            {
                DataContext = viewModel,
            };
            desktop.MainWindow = mainWindow;

            // Save open drafts and stop background sync before the window goes, while the editors still exist.
            // Awaited here rather than blocked on in Exit: ShutdownAsync continues on the UI thread, so
            // waiting for it there could never finish and always ran out the timeout.
            var shutDown = false;
            Task? shutdown = null;
            mainWindow.Closing += async (_, e) =>
            {
                if (shutDown)
                    return;

                e.Cancel = true;

                // A second close while the first is still saving (X clicked twice) waits for the same shutdown
                shutdown ??= viewModel.ShutdownAsync();
                try
                {
                    // Don't hold up closing for long
                    await shutdown.WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Shutdown did not finish: {ex.GetType().Name}");
                }

                if (!shutDown)
                {
                    shutDown = true;
                    mainWindow.Close();
                }
            };

            _ = LoadMainWindowAsync(viewModel);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task LoadMainWindowAsync(MainWindowViewModel viewModel)
    {
        try
        {
            var bootstrapper = new ApplicationBootstrapper(
                AppDataPaths.DatabasePath,
                new JsonAppSettingsStore(AppDataPaths.SettingsPath));
            var data = await bootstrapper.LoadMainWindowDataAsync().ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() => viewModel.ApplyLoadedData(data));
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() => viewModel.ApplyLoadError(exception));
        }
    }
}

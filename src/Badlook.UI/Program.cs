using Avalonia;
using System;
using System.IO;
using Badlook.UI.Services;
using Badlook.UI.Views.Editor;

namespace Badlook.UI;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        LoadEnvironmentFile();
        if (OperatingSystem.IsLinux())
            LinuxWebKit.ConfigureRenderer();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static void LoadEnvironmentFile()
    {
#if DEBUG
        var envPath = Path.Combine(Directory.GetCurrentDirectory(), ".env");
        if (File.Exists(envPath))
        {
            // Variables set in the shell win, so a single run can override .env (e.g. BADLOOK_DATA_DIR=...)
            DotNetEnv.Env.NoClobber().Load(envPath);
            Console.WriteLine($"Loaded environment from: {envPath}");
        }

#endif
        if (AppDataPaths.DataDirectory is { } dataDirectory)
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(dataDirectory);
            else
                Directory.CreateDirectory(dataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Console.WriteLine($"Dev: using data directory {dataDirectory} (database and settings.json)");
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Windows: skip WinUI composition, which deadlocks on window close in Avalonia 12.0.4
            // (WinUiCompositedWindow.Dispose vs. the compositor thread), so closing never ended the app
            .With(new Win32PlatformOptions
            {
                CompositionMode = [Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface],
            })
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}

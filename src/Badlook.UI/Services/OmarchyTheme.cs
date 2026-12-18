using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Badlook.UI.Services;

public sealed record OmarchyTheme(bool Dark, int Size, Color Background, Color Foreground, Color Accent,
    Color Sidebar, Color Hover, Color Selection, Color Divider, Color Error, Color Success)
{
    // Only read literal RGB values. Neither TOML file supplies raw CSS or JavaScript.
    public static OmarchyTheme? Parse(string colors, string shell)
    {
        var values = new Dictionary<string, Color>();
        foreach (Match match in Regex.Matches(colors, """(?m)^[ \t]*(\w+)\s*=\s*["'](#[\da-fA-F]{6})["']"""))
            values[match.Groups[1].Value] = Color.Parse(match.Groups[2].Value);

        if (!values.TryGetValue("background", out var bg) || !values.TryGetValue("foreground", out var fg)
            || !values.TryGetValue("accent", out var accent) || bg == fg)
            return null;

        var size = 14;
        var font = false;
        foreach (var line in shell.Split('\n'))
        {
            var setting = line.Split('#')[0].Trim();
            if (setting.StartsWith('['))
                font = setting == "[font]";
            var pair = setting.Split('=', 2);
            if (font && pair.Length == 2 && pair[0].Trim() == "base-size" && int.TryParse(pair[1], out var n))
                size = Math.Clamp(n, 10, 24);
        }

        return new(Brightness(bg) < Brightness(fg), size, bg, fg, accent,
            values.GetValueOrDefault("dark_background", Blend(bg, fg, .05)),
            values.GetValueOrDefault("lighter_background", Blend(bg, fg, .09)),
            values.GetValueOrDefault("selection", Blend(bg, accent, .25)),
            values.GetValueOrDefault("muted", Blend(bg, fg, .25)),
            values.GetValueOrDefault("red", fg), values.GetValueOrDefault("green", fg));
    }

    private static double Brightness(Color c) => .299 * c.R + .587 * c.G + .114 * c.B;

    private static Color Blend(Color a, Color b, double amount)
    {
        byte Mix(byte x, byte y) => (byte)Math.Round(x + (y - x) * amount);
        return Color.FromRgb(Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B));
    }

    internal static string Hex(Color color) => $"#{color.R:x2}{color.G:x2}{color.B:x2}";

    internal void Apply(App app)
    {
        // Views hold StaticResource references, so update the brushes in place.
        void Set(string key, Color value) => ((SolidColorBrush)app.Resources[key + "Brush"]!).Color = value;
        Set("Surface", Background);
        Set("Sidebar", Sidebar);
        Set("Hover", Hover);
        Set("Selected", Selection);
        Set("Divider", Divider);
        Set("RowDivider", Blend(Background, Divider, .5));
        Set("TextPrimary", Foreground);
        Set("TextSecondary", Blend(Foreground, Background, .12));
        Set("TextMuted", Blend(Foreground, Background, .27));
        Set("Accent", Accent);
        Set("ButtonTint", Blend(Background, Accent, .09));
        Set("ButtonOutline", Blend(Background, Accent, .55));
        Set("Error", Error);
        Set("Success", Success);
        var ink = Brightness(Accent) > 145 ? Colors.Black : Colors.White;
        Set("OnAccent", ink);
        Set("OnAccentHover", Color.FromArgb(38, ink.R, ink.G, ink.B));
        Set("InactiveHeader", Blend(Accent, Background, .21));
        app.Resources["SystemAccentColor"] = Accent;
        app.Resources["SystemAccentColorDark1"] = Blend(Accent, Colors.Black, .1);
        app.Resources["SystemAccentColorDark2"] = Blend(Accent, Colors.Black, .2);
        app.Resources["SystemAccentColorLight1"] = Blend(Accent, Colors.White, .12);
        app.Resources["BaseFontSize"] = (double)Size;
        app.Resources["ReadingFontSize"] = Size + .5;
        app.RequestedThemeVariant = Dark ? ThemeVariant.Dark : ThemeVariant.Light;
    }

    internal static void Follow(App app)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var palette = Path.Combine(home, ".local/state/omarchy/current/theme/colors.toml");
        var shell = Path.Combine(home, ".config/omarchy/shell.toml");
        if (!File.Exists(palette))
            return;

        // Theme changes replace the whole directory. Reopen by path and keep the last
        // valid palette during the swap, even when two themes share a file timestamp.
        var generation = Path.Combine(home, ".local/state/omarchy/current/theme.generation");
        (DateTime, DateTime, DateTime)? loaded = null;
        void Refresh()
        {
            try
            {
                var stamp = (File.GetLastWriteTimeUtc(generation), File.GetLastWriteTimeUtc(palette), File.GetLastWriteTimeUtc(shell));
                if (loaded == stamp)
                    return;

                var theme = Parse(File.ReadAllText(palette), File.Exists(shell) ? File.ReadAllText(shell) : "");
                if (theme == null)
                    return;
                loaded = stamp;
                if (theme != app.Theme)
                    app.SetTheme(theme);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Retry on the next tick.
            }
        }

        Refresh();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => Refresh();
        timer.Start();
    }
}

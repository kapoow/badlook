using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;
using Avalonia.Media;
using Avalonia.Styling;
using Badlook.UI.Views;
using Badlook.UI.Services;

namespace Badlook.UI.Tests;

[Collection("Headless")]
public sealed class OmarchyThemeTests
{
    [Fact]
    public async Task SwitchUpdatesAnExistingWindowAndHtmlReader()
    {
        await TestApp.Session.Dispatch(() =>
        {
            var app = Assert.IsType<App>(Application.Current);
            var original = app.Theme;
            var light = OmarchyTheme.Parse("""
                background = "#ffffff"
                foreground = "#222222"
                accent = "#335588"
                """, "")!;
            app.SetTheme(light);
            var window = new MainWindow();
            var reader = new MailHtmlView { Html = "<p>Hello</p>" };
            var button = new Button { Classes = { "accent" }, Content = "Save" };
            window.Content = new StackPanel { Children = { button, reader } };
            window.Show();
            try
            {
                var presenter = button.GetVisualDescendants().OfType<ContentPresenter>().First();
                Assert.Equal(new CornerRadius(2), button.CornerRadius);
                Assert.Same(app.Resources["ButtonTintBrush"], presenter.Background);
                Assert.Same(app.Resources["TextPrimaryBrush"], presenter.Foreground);
                var tint = Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Background).Color;
                var dark = light with { Dark = true, Background = light.Foreground, Foreground = light.Background, Size = 16 };
                app.SetTheme(dark);
                Assert.NotEqual(tint, Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Background).Color);
                Assert.Equal(ThemeVariant.Dark, window.ActualThemeVariant);
                Assert.Equal(dark.Background, Assert.IsAssignableFrom<ISolidColorBrush>(window.Background).Color);
                Assert.Contains("#ffffff", reader.Text);
                Assert.Contains("16px", reader.Text);
                Assert.Contains("Hello", reader.Text);
            }
            finally
            {
                window.Close();
                app.SetTheme(original ?? light);
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("#1a1b26", "#a9b1d6", true)]
    [InlineData("#eff1f5", "#4c4f69", false)]
    public void ReadsPaletteAndOnlyTheFontSection(string background, string foreground, bool dark)
    {
        var theme = OmarchyTheme.Parse($"""
            background = "{background}"
            foreground = "{foreground}"
            accent = "#7aa2f7"
            """, "[font]\nbase-size = 16 # pixels\n[bar]\nbase-size = 12");

        Assert.NotNull(theme);
        Assert.Equal(dark, theme.Dark);
        Assert.Equal(Color.Parse(background), theme.Background);
        Assert.Equal(16, theme.Size);
    }

    [Fact]
    public void IncompletePaletteDuringSwitchIsIgnored()
    {
        Assert.Null(OmarchyTheme.Parse("background = \"#000000\"\nforeground = \"#ffffff\"", ""));
    }
}

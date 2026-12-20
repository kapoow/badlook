using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Badlook.Core.Mail;
using Badlook.UI.Services;
using NativeWebView.Core;
using WebView = NativeWebView.Controls.NativeWebView;

namespace Badlook.UI.Views.Editor;

/// <summary>Formatting at the cursor, for the toolbar.</summary>
public sealed record EditorFormat(bool Bold, bool Italic, bool Underline, bool UnorderedList, bool OrderedList, bool Link);

/// <summary>
/// Rich-text editor for a mail body: the Squire editor (Editor/editor.html) in a native web view,
/// WebView2 on Windows and WebKitGTK on Linux. <see cref="Html"/> is the body as the editor's HTML.
/// The web view is a native window drawn on top of the Avalonia window, so nothing Avalonia draws can
/// overlap it (popups are separate windows and are fine); hide it with IsVisible instead.
/// Without a web view (headless, or WebKitGTK not installed) it falls back to plain-text editing.
/// </summary>
public sealed class HtmlEditor : Decorator
{
    public static readonly StyledProperty<string> HtmlProperty =
        AvaloniaProperty.Register<HtmlEditor, string>(nameof(Html), string.Empty, defaultBindingMode: BindingMode.TwoWay);

    private static readonly Lazy<bool> WebViewAvailable = new(CheckWebViewAvailable);

    private WebView? _webView;
    private TextBox? _plainText;
    internal static readonly Uri EditorPage = new(Path.Combine(AppContext.BaseDirectory, "Editor", "editor.html"));

    internal static bool IsEditorPage(Uri? uri) =>
        uri is { IsAbsoluteUri: true, IsFile: true } && uri.AbsoluteUri == EditorPage.AbsoluteUri;
    private bool _ready;
    private int _session;
    private int _sequence;
    private bool _focusWhenReady;
    private bool _hasNativeFocus;
    internal bool HasNativeFocus => _hasNativeFocus;
    private bool _startWhenShown;
    private bool _focusingEditor;

    // The HTML the page (or the plain-text box) has: what it last reported or was given
    private string? _shown;

    /// <summary>
    /// Plain-text editing instead of the web view, e.g. for screenshots, which render headless.
    /// </summary>
    public static bool UsePlainTextEditor { get; set; }

    public string Html
    {
        get => GetValue(HtmlProperty);
        set => SetValue(HtmlProperty, value);
    }

    public event EventHandler<EditorFormat>? FormatChanged;

    /// <summary>Ctrl+Enter in the editor.</summary>
    public event EventHandler? SendRequested;

    /// <summary>Esc in the editor.</summary>
    public event EventHandler? EscapePressed;

    /// <summary>The editor was clicked or got focus; clicks in the web view never reach Avalonia.</summary>
    public event EventHandler? EditorFocused;

    public bool IsRichText => _webView != null;

    /// <summary>The editor chose between the web view and plain text (it does when it is attached).</summary>
    public event EventHandler? IsRichTextChanged;

    public void FocusEditor()
    {
        if (_focusingEditor)
            return;

        _focusingEditor = true;
        try
        {
            if (_plainText != null)
            {
                _plainText.Focus();
            }
            else if (_ready)
            {
                _ = RunAsync("badlook.focus()");
                SetNativeFocus(true, force: true);
            }
            else if (IsEffectivelyVisible)
            {
                // Taken once the page is ready, unless focus has gone somewhere else by then. A hidden editor
                // (a draft reopened minimized) doesn't queue one: it would take the keyboard much later, from
                // whatever field the user is typing in by then
                _focusWhenReady = true;
            }
        }
        finally
        {
            _focusingEditor = false;
        }
    }

    /// <summary>Runs an editor command (bold, italic, underline, unorderedList, orderedList, quote, unquote, removeLink, clearFormatting).</summary>
    public async Task RunCommandAsync(string name)
    {
        await RunAsync($"badlook.command({JsonSerializer.Serialize(name)})");
        ReturnNativeFocus();
    }

    public async Task MakeLinkAsync(string url)
    {
        await RunAsync($"badlook.makeLink({JsonSerializer.Serialize(url)})");
        ReturnNativeFocus();
    }

    /// <summary>
    /// After a toolbar button: the page refocuses itself, but the click went to Avalonia's window, which then
    /// holds the keyboard (on Windows, and with a click-to-focus window manager on Linux). Typing was lost
    /// until the editor was clicked.
    /// </summary>
    private void ReturnNativeFocus()
    {
        // A toolbar command also enters the body from To/Subject, where _hasNativeFocus is false.
        // Don't take the keyboard if the draft was hidden or the window deactivated while awaiting the script.
        if (_ready && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is Window { IsActive: true })
        {
            SetNativeFocus(true, force: true);
        }
    }

    /// <summary>The address of the link at the cursor, or empty.</summary>
    public async Task<string> GetLinkAtCursorAsync()
    {
        return DecodeString(await RunAsync("badlook.selectedLink()")) ?? string.Empty;
    }

    /// <summary>
    /// Brings <see cref="Html"/> up to date with the page, including the last moment of typing.
    /// </summary>
    public async Task<bool> FlushAsync()
    {
        // Plain text is bound directly. A page that hasn't loaded content can't have edits.
        if (!_ready || _shown == null)
            return true;

        var page = _webView;
        var owner = DataContext;
        var result = DecodeString(await RunAsync("badlook.read()"));
        if (page != _webView || owner != DataContext || result == null)
            return false;
        try
        {
            using var document = JsonDocument.Parse(result);
            return ApplySnapshot(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool ApplySnapshot(JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object || Html != _shown ||
            !snapshot.TryGetProperty("session", out var session) || session.ValueKind != JsonValueKind.Number ||
            !session.TryGetInt32(out var id) || id != _session ||
            !snapshot.TryGetProperty("sequence", out var sequence) || sequence.ValueKind != JsonValueKind.Number ||
            !sequence.TryGetInt32(out var number) || number <= _sequence ||
            !snapshot.TryGetProperty("html", out var body) || body.ValueKind != JsonValueKind.String)
            return false;

        _sequence = number;
        OnPageChanged(body.GetString()!);
        return true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Application.Current is App app)
            app.ThemeChanged += ApplyTheme;

        if (UsePlainTextEditor || !WebViewAvailable.Value)
        {
            ShowPlainText();
            return;
        }

        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            // Focus moving to an Avalonia control, or to another app, leaves the web view
            topLevel.AddHandler(GotFocusEvent, OnAvaloniaGotFocus, RoutingStrategies.Bubble);
            if (topLevel is Window window)
            {
                window.Deactivated += OnWindowDeactivated;
            }
        }

        // Started once the editor is on screen: WebView2 never finished starting in a hidden editor, so a draft
        // reopened minimized came up blank when restored. Checked after layout,
        // when the draft's visibility bindings have been applied
        _startWhenShown = true;
        Dispatcher.UIThread.Post(StartWebViewIfShown, DispatcherPriority.Loaded);
    }

    private void StartWebViewIfShown()
    {
        if (!_startWhenShown || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) == null)
            return;

        _startWhenShown = false;
        _ = StartWebViewAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (Application.Current is App app)
            app.ThemeChanged -= ApplyTheme;
        base.OnDetachedFromVisualTree(e);
        _startWhenShown = false;

        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            topLevel.RemoveHandler(GotFocusEvent, OnAvaloniaGotFocus);
            if (topLevel is Window window)
            {
                window.Deactivated -= OnWindowDeactivated;
            }
        }

        // Each attach starts a fresh page from Html; a draft that went away doesn't keep its web view
        var webView = _webView;
        _webView = null;
        _plainText = null;
        _ready = false;
        _hasNativeFocus = false;
        _shown = null;
        Child = null;
        webView?.Dispose();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == HtmlProperty)
        {
            ShowHtmlIfChanged();
        }
        else if (change.Property == IsVisibleProperty)
        {
            if (IsVisible)
            {
                ShowHtmlIfChanged();
                Dispatcher.UIThread.Post(StartWebViewIfShown, DispatcherPriority.Loaded);
            }
            else if (_ready)
            {
                // The draft is shown elsewhere now (e.g. expanded): hand over what was typed last
                SetNativeFocus(false);
                _ = FlushAsync();
            }
        }
    }

    private async Task StartWebViewAsync()
    {
        WebView webView = OperatingSystem.IsWindows() ? new WindowsEditorWebView() : new WebView();
        _webView = webView;
        var navigating = false;

        // On Linux page messages arrive on the GTK thread
        webView.WebMessageReceived += (_, e) =>
        {
            var raw = e.Message ?? e.Json;
            Dispatcher.UIThread.Post(() =>
            {
                if (_webView == webView && navigating && IsEditorPage(webView.CurrentUrl))
                {
                    OnPageMessage(raw);
                }
            });
        };

        // The page is the editor and nothing else: no reloads, link clicks or dropped files replace it
        webView.NavigationStarted += (_, e) =>
        {
            e.Cancel = navigating || e.IsRedirected || !IsEditorPage(e.Uri);
            if (!e.Cancel) navigating = true;
        };
        webView.NewWindowRequested += (_, e) => e.Handled = true;

        Child = webView;
        IsRichTextChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            var editorProfile = Path.Combine(Path.GetDirectoryName(AppDataPaths.DatabasePath)!, "EditorWebView");
            Badlook.Storage.ProfileDirectory.EnsureExists(editorProfile);
            webView.InstanceConfiguration.EnvironmentOptions.UserDataFolder = editorProfile;
            await webView.InitializeAsync();
            if (_webView != webView)
                return;

            webView.IsDevToolsEnabled = false;
            webView.Navigate(EditorPage);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not start the editor, using plain text: {ex.GetType().Name}");
            if (_webView == webView)
            {
                _webView = null;
                webView.Dispose();
                ShowPlainText();
            }
        }
    }

    private void OnPageMessage(string? raw)
    {
        if (raw == null)
            return;

        JsonElement message;
        try
        {
            // Some backends hand the JSON string over encoded once more
            using var outer = JsonDocument.Parse(raw);
            var json = outer.RootElement.ValueKind == JsonValueKind.String ? outer.RootElement.GetString()! : raw;
            using var document = JsonDocument.Parse(json);
            message = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }

        if (message.ValueKind != JsonValueKind.Object)
            return;
        string? Text(string name) => message.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        bool Flag(string name) => message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        var type = Text("type");
        if (!_ready && type != "ready") return;

        switch (type)
        {
            case "ready" when !_ready:
                _ready = true;
                ApplyTheme();
                if (_webView != null && _webView.TryGetViewHandle(out var handle))
                {
                    LinuxWebKit.EnableSpellChecking(handle.Handle);
                }

                _shown = null;
                ShowHtmlIfChanged();
                if (_focusWhenReady)
                {
                    _focusWhenReady = false;
                    FocusEditor();
                }

                break;
            case "changed":
                ApplySnapshot(message);
                break;
            case "format":
                FormatChanged?.Invoke(this, new EditorFormat(
                    Flag("bold"),
                    Flag("italic"),
                    Flag("underline"),
                    Flag("unorderedList"),
                    Flag("orderedList"),
                    Flag("link")));
                break;
            case "focus":
                SetNativeFocus(true, force: OperatingSystem.IsLinux());
                EditorFocused?.Invoke(this, EventArgs.Empty);
                break;
            case "shortcut":
                var key = Text("key");
                (key == "send" ? SendRequested : key == "escape" ? EscapePressed : null)?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void OnPageChanged(string html)
    {
        _shown = html;
        SetCurrentValue(HtmlProperty, html);
    }

    /// <summary>
    /// Gives the page the current Html when it has something else. Waits while hidden, so a draft
    /// shown elsewhere doesn't reload this copy on every change.
    /// </summary>
    private void ShowHtmlIfChanged()
    {
        if (Html == _shown || !IsVisible)
            return;

        if (_plainText != null)
        {
            _shown = Html;
            _plainText.Text = MailHtml.ToText(Html);
        }
        else if (_ready)
        {
            _shown = Html;
            _sequence = 0;
            _ = RunAsync($"badlook.setHtml({JsonSerializer.Serialize(Html)}, {++_session})");
        }
    }

    private void ShowPlainText()
    {
        var textBox = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = false,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Top,
            FontSize = 14.5,
            Padding = new Thickness(0, 12, 0, 0),
        };
        textBox.Classes.Add("bare");
        ScrollViewer.SetVerticalScrollBarVisibility(textBox, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);

        _shown = Html;
        textBox.Text = MailHtml.ToText(Html);
        textBox.TextChanged += (_, _) =>
        {
            var html = MailHtml.FromText(textBox.Text ?? string.Empty);
            if (html != _shown)
            {
                OnPageChanged(html);
            }
        };
        textBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = true;
                SendRequested?.Invoke(this, EventArgs.Empty);
            }
        };

        _plainText = textBox;
        Child = textBox;
        IsRichTextChanged?.Invoke(this, EventArgs.Empty);
        if (_focusWhenReady)
        {
            _focusWhenReady = false;
            textBox.Focus();
        }
    }

    // Change the page root only. Squire serializes the editable subtree for drafts and sending.
    private void ApplyTheme()
    {
        if (!_ready || Application.Current is not App { Theme: { } theme })
            return;

        _ = RunAsync($$"""
            document.documentElement.style.cssText =
                "color-scheme: {{(theme.Dark ? "dark" : "light")}}; --surface: {{OmarchyTheme.Hex(theme.Background)}}; " +
                "--ink: {{OmarchyTheme.Hex(theme.Foreground)}}; --accent: {{OmarchyTheme.Hex(theme.Accent)}}; " +
                "--divider: {{OmarchyTheme.Hex(theme.Divider)}}; --size: {{theme.Size}}px;";
            """);
    }

    private async Task<string?> RunAsync(string script)
    {
        var webView = _webView;
        if (webView == null || !_ready || !IsEditorPage(webView.CurrentUrl))
            return null;

        try
        {
            return await webView.ExecuteScriptAsync(script);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Editor script failed: {ex.GetType().Name}");
            return null;
        }
    }

    private void OnAvaloniaGotFocus(object? sender, RoutedEventArgs e)
    {
        // Tab into the editor puts Avalonia's focus on the web view control: that's focus going in, not out.
        // Treated as leaving, it kept the keyboard on Avalonia's window and typing was lost.
        if (_webView != null && e.Source is Visual source && (source == this || this.IsVisualAncestorOf(source)))
        {
            FocusEditor();
            return;
        }

        ReleaseEditorFocus();
    }

    internal void ReleaseEditorFocus()
    {
        _focusWhenReady = false;
        SetNativeFocus(false);
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        // X11 also deactivates the host when focus moves into its WebKit child.
        // Moving focus back here would send the next keystroke to the previous field.
        if (!OperatingSystem.IsLinux())
            SetNativeFocus(false);
    }

    /// <param name="force">Hand the keyboard over again even if the editor should already have it.</param>
    private void SetNativeFocus(bool focusIn, bool force = false)
    {
        if ((_hasNativeFocus == focusIn && !force) || _webView == null || !_webView.TryGetViewHandle(out var handle))
            return;

        _hasNativeFocus = focusIn;
        if (OperatingSystem.IsWindows())
        {
            // The page's own focus() doesn't move Windows' keyboard focus into WebView2; its controller does.
            // Going out needs nothing: focus moving to an Avalonia control or another app takes it along
            if (focusIn)
            {
                try
                {
                    _webView.MoveFocus(NativeWebViewFocusMoveDirection.Programmatic);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Could not give the editor keyboard focus: {ex.GetType().Name}");
                }
            }

            return;
        }

        var hostWindow = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        LinuxWebKit.SetFocus(handle.Handle, hostWindow, focusIn);
    }

    /// <summary>
    /// Script results come back JSON-encoded ("<div>..." for a string).
    /// </summary>
    private static string? DecodeString(string? result)
    {
        if (string.IsNullOrEmpty(result) || result == "null")
            return null;

        try
        {
            return JsonSerializer.Deserialize<string>(result);
        }
        catch (JsonException)
        {
            return result;
        }
    }

    private static bool CheckWebViewAvailable()
    {
        try
        {
            if (OperatingSystem.IsLinux() && !NativeLibrary.TryLoad("libwebkit2gtk-4.1.so.0", out _))
            {
                Console.WriteLine("WebKitGTK 4.1 is not installed; mail is written as plain text");
                return false;
            }

            NativeWebViewRuntime.EnsureCurrentPlatformRegistered();
            var diagnostics = NativeWebViewRuntime.GetCurrentPlatformDiagnostics();
            if (!diagnostics.IsReady)
            {
                foreach (var issue in diagnostics.Issues)
                {
                    Console.WriteLine($"Editor web view: {issue.Severity}: details hidden");
                }

                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"No web view for the editor: {ex.GetType().Name}");
            return false;
        }
    }
}

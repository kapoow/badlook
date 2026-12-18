using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Badlook.Core.Mail;
using Badlook.Sync;
using Badlook.UI.Services;
using TheArtOfDev.HtmlRenderer.Avalonia;
using TheArtOfDev.HtmlRenderer.Core.Entities;

namespace Badlook.UI.Views;

/// <summary>
/// Shows an HTML mail body without loading anything (see <see cref="RemoteContent"/>). Set <see cref="Html"/>,
/// never <c>Text</c>: Html goes through <see cref="RemoteContent.PrepareForDisplay"/> first.
/// HtmlRenderer otherwise downloads images and stylesheets, fetches frame addresses, reads local files and
/// network shares, and opens any link with the system launcher.
/// With <see cref="AllowRemoteImages"/> (the reader's choice, per message) remote images are downloaded by
/// <see cref="ImageService"/>, never by the renderer itself.
/// </summary>
public class MailHtmlView : HtmlLabel
{
    public static readonly StyledProperty<string?> HtmlProperty =
        AvaloniaProperty.Register<MailHtmlView, string?>(nameof(Html));

    public static readonly StyledProperty<bool> AllowRemoteImagesProperty =
        AvaloniaProperty.Register<MailHtmlView, bool>(nameof(AllowRemoteImages));

    public static readonly StyledProperty<RemoteImageService?> ImageServiceProperty =
        AvaloniaProperty.Register<MailHtmlView, RemoteImageService?>(nameof(ImageService));

    // The same image often appears several times (spacers, icons); one download each, for this message only
    private readonly Dictionary<string, Task<byte[]?>> _downloads = new(StringComparer.Ordinal);
    private CancellationTokenSource _downloadsCancellation = new();

    public MailHtmlView()
    {
        ImageLoad += (_, e) =>
        {
            if (RemoteContent.MayLoadImage(e.Event.Src))
                return;

            // Finish the image as "no image" without the renderer ever resolving its source
            e.Event.Handled = true;
            if (AllowRemoteImages && ImageService is { } service && RemoteContent.MayLoadRemoteImage(e.Event.Src))
            {
                _ = LoadRemoteImageAsync(service, e.Event, _downloadsCancellation.Token);
                return;
            }

            e.Event.Callback();
        };

        // The renderer has no way to skip a stylesheet; handing it an empty one keeps it from fetching
        StylesheetLoad += (_, e) => e.Event.SetStyleSheet = "/* external stylesheets are not loaded */";

        LinkClicked += (_, e) =>
        {
            var link = e.Event.Link;

            // In-page anchors scroll within the message
            if (link.StartsWith('#'))
                return;

            e.Event.Handled = true;
            if (RemoteContent.MayOpenLink(link))
            {
                _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(new Uri(link));
            }
        };
    }

    public string? Html
    {
        get => GetValue(HtmlProperty);
        set => SetValue(HtmlProperty, value);
    }

    public bool AllowRemoteImages
    {
        get => GetValue(AllowRemoteImagesProperty);
        set => SetValue(AllowRemoteImagesProperty, value);
    }

    public RemoteImageService? ImageService
    {
        get => GetValue(ImageServiceProperty);
        set => SetValue(ImageServiceProperty, value);
    }

    private async Task LoadRemoteImageAsync(RemoteImageService service, HtmlImageLoadEventArgs image, CancellationToken cancellationToken)
    {
        Bitmap? bitmap = null;
        try
        {
            if (!_downloads.TryGetValue(image.Src, out var download))
            {
                download = service.FetchAsync(image.Src, cancellationToken);
                _downloads[image.Src] = download;
            }

            if (await download is { } bytes && !cancellationToken.IsCancellationRequested)
            {
                using var stream = new MemoryStream(bytes);
                bitmap = new Bitmap(stream);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not an image Skia can decode (SVG, a broken file): left out like a blocked one
        }
        catch (OperationCanceledException)
        {
        }

        // Another message is showing by now; the renderer this image belonged to is gone
        if (cancellationToken.IsCancellationRequested)
            return;

        // A failed image keeps its place in the layout but draws nothing, instead of the renderer's red cross
        await Dispatcher.UIThread.InvokeAsync(() => image.Callback(bitmap ?? EmptyImage()));
    }

    private static WriteableBitmap EmptyImage() =>
        new(new PixelSize(1, 1), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);

    private void Render()
    {
        _downloadsCancellation.Cancel();
        _downloadsCancellation.Dispose();
        _downloadsCancellation = new CancellationTokenSource();
        _downloads.Clear();

        ApplyTheme();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Application.Current is App app)
        {
            app.ThemeChanged += ApplyTheme;
            ApplyTheme();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (Application.Current is App app)
            app.ThemeChanged -= ApplyTheme;
        base.OnDetachedFromVisualTree(e);
    }

    // Keep the per-message download cache when only the palette changes.
    private void ApplyTheme()
    {
        if (Html is not { } html)
        {
            Text = null;
            return;
        }

        var theme = (Application.Current as App)?.Theme;
        var clean = RemoteContent.PrepareForDisplay(html, AllowRemoteImages && ImageService != null, theme?.Dark == true);
        Text = theme == null ? clean : $$"""
            <style>body { color: {{OmarchyTheme.Hex(theme.Foreground)}}; font-size: {{theme.Size}}px; }
            a { color: {{OmarchyTheme.Hex(theme.Accent)}}; }</style>
            {{clean}}
            """;
    }

    // Styled like the HtmlLabel it is
    protected override Type StyleKeyOverride => typeof(HtmlLabel);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == HtmlProperty
            || change.Property == AllowRemoteImagesProperty
            || change.Property == ImageServiceProperty)
        {
            Render();
        }
    }
}

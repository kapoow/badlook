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
    private const int MaxImages = 32;
    private ImageDownloadBudget _downloadBudget = new();
    private int _imageCount;
    private long _remainingPixels;
    private long _remainingBytes;
    private CancellationTokenSource _downloadsCancellation = new();

    public MailHtmlView()
    {
        ImageLoad += (_, e) =>
        {
            // All images, including inline data, share the same render budget.
            e.Event.Handled = true;
            if (++_imageCount > MaxImages)
            {
                e.Event.Callback();
                return;
            }
            if (RemoteContent.MayLoadImage(e.Event.Src))
            {
                Bitmap? bitmap = null;
                try
                {
                    var src = e.Event.Src;
                    var bytes = Convert.FromBase64String(src[(src.IndexOf(',') + 1)..]);
                    if (RasterImage.MediaType(bytes) == src[5..src.IndexOf(';')])
                        bitmap = DecodeImage(bytes);
                }
                catch (FormatException) { }
                e.Event.Callback(bitmap ?? EmptyImage());
                return;
            }
            if (AllowRemoteImages && ImageService is { } service && RemoteContent.MayLoadRemoteImage(e.Event.Src))
            {
                _ = LoadRemoteImageAsync(service, e.Event, _downloadsCancellation.Token);
                return;
            }

            e.Event.Callback();
        };

        // The renderer has no way to skip a stylesheet; handing it an empty one keeps it from fetching
        StylesheetLoad += (_, e) => e.Event.SetStyleSheet = "/* external stylesheets are not loaded */";

        PointerMoved += (_, e) => PreviewLink(Container?.GetLinkAt(e.GetPosition(this)));
        PointerExited += (_, _) => PreviewLink(null);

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

    private string? _previewLink;

    private void PreviewLink(string? link)
    {
        if (link == _previewLink)
            return;
        _previewLink = link;
        ToolTip.SetIsOpen(this, false);
        if (!RemoteContent.MayOpenLink(link))
        {
            ToolTip.SetTip(this, null);
            return;
        }

        var uri = new Uri(link!);
        var destination = uri.Scheme is "http" or "https" ? new UriBuilder(uri) { Host = uri.IdnHost }.Uri : uri;
        ToolTip.SetTip(this, new TextBlock
        {
            Text = destination.AbsoluteUri, MaxWidth = 520,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxLines = 5,
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
        });
        ToolTip.SetIsOpen(this, true);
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
                download = service.FetchAsync(image.Src, cancellationToken, _downloadBudget);
                _downloads[image.Src] = download;
            }

            if (await download is { } bytes && !cancellationToken.IsCancellationRequested)
            {
                bitmap = DecodeImage(bytes);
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

    internal static bool FitsImageBudget(int width, int height, long remaining) =>
        width is > 0 and <= 8192 && height is > 0 and <= 8192 &&
        (long)width * height <= Math.Min(8_000_000, remaining);

    private Bitmap? DecodeImage(byte[] bytes)
    {
        if (bytes.Length > _remainingBytes)
            return null;
        _remainingBytes -= bytes.Length;
        try
        {
            using var codec = SkiaSharp.SKCodec.Create(new MemoryStream(bytes));
            if (codec == null || !FitsImageBudget(codec.Info.Width, codec.Info.Height, _remainingPixels))
                return null;
            _remainingPixels -= (long)codec.Info.Width * codec.Info.Height;
            using var stream = new MemoryStream(bytes);
            return new Bitmap(stream);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static WriteableBitmap EmptyImage() =>
        new(new PixelSize(1, 1), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);

    private void Render()
    {
        _downloadsCancellation.Cancel();
        _downloadsCancellation.Dispose();
        _downloadsCancellation = new CancellationTokenSource();
        _downloads.Clear();
        _downloadBudget = new ImageDownloadBudget();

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
        PreviewLink(null);
        _imageCount = 0;
        _remainingBytes = 24 * 1024 * 1024;
        _remainingPixels = 16_000_000;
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

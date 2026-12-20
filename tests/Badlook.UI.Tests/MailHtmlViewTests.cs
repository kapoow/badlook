using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Badlook.Sync;
using Badlook.UI.Views;
using TheArtOfDev.HtmlRenderer.Avalonia;

namespace Badlook.UI.Tests;

/// <summary>
/// Renders hostile HTML mail with the real renderer (headless, Skia) against a local HTTP server and
/// checks what gets requested. The bare HtmlLabel run proves the test sees every kind of fetch.
/// </summary>
[Collection("Headless")]
public sealed class MailHtmlViewTests : IDisposable
{
    private static HeadlessUnitTestSession Session => TestApp.Session;

    private readonly HttpListener _server = new();
    private readonly ConcurrentQueue<string> _requests = new();
    private readonly string _baseUrl;

    public MailHtmlViewTests()
    {
        var port = FreePort();
        _baseUrl = $"http://127.0.0.1:{port}";
        _server.Prefixes.Add(_baseUrl + "/");
        _server.Start();
        _ = ServeAsync();
    }

    [Fact]
    public async Task HoverShowsDestinationAndClearsWhenMessageChanges()
    {
        await Session.Dispatch(() =>
        {
            var view = new MailHtmlView { Html = "<a href='https://actual.example/path'>Different website</a>" };
            var window = new Window { Width = 480, Height = 200, Content = view };
            window.Show();
            try
            {
                window.CaptureRenderedFrame();
                window.MouseMove(new Point(18, 12));
                Assert.Equal("https://actual.example/path", Assert.IsType<TextBlock>(ToolTip.GetTip(view)).Text);
                view.Html = "<p>Other message</p>";
                Assert.Null(ToolTip.GetTip(view));
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    private string HostileMail => HostileMailWith($"""
        <iframe src="{_baseUrl}/frame"></iframe>
        <IFRAME SRC="{_baseUrl}/upper-frame"></IFRAME>
        """);

    private string HostileMailWith(string extra = "") => $"""
        <html><head><link rel="stylesheet" href="{_baseUrl}/style.css"></head>
        <body>
          <p>Hej Alice</p>
          <img src="{_baseUrl}/tracker.png" width="1" height="1">
          <div style="background-image: url({_baseUrl}/background.png); width: 50px; height: 50px">x</div>
          {extra}
        </body></html>
        """;

    [Fact]
    public void BareRenderer_FetchesEverything()
    {
        var html = HostileMail;
        Render(() => new HtmlLabel { Text = html });

        var requested = _requests.ToHashSet();
        Assert.Contains("/tracker.png", requested);
        Assert.Contains("/background.png", requested);
        Assert.Contains("/style.css", requested);
        Assert.Contains("/frame", requested);
        Assert.Contains("/upper-frame", requested);
    }

    [Fact]
    public void MailHtmlView_FetchesNothing()
    {
        var html = HostileMail;
        Render(() => new MailHtmlView { Html = html });

        Assert.Empty(_requests);
    }

    [Fact]
    public void MailHtmlView_LoadHandlersBlockOnTheirOwn()
    {
        // Text skips the cleaning in PrepareForDisplay, so this checks the second layer by itself:
        // images and stylesheets are stopped at load time too (frames can only be stopped by cleaning)
        var html = HostileMailWith();
        Render(() => new MailHtmlView { Text = html });

        Assert.Empty(_requests);
    }

    [Fact]
    public void MailHtmlView_LoadsRemoteImagesOnlyWhenAllowedAndOnlyThroughTheService()
    {
        var html = $"""
            <p>Hej</p>
            <img src="{_baseUrl}/logo.png" width="10" height="10">
            <img src="{_baseUrl}/logo.png" width="10" height="10">
            <div style="background-image: url({_baseUrl}/background.png); width: 50px; height: 50px">x</div>
            <img src="file:///etc/passwd">
            """;
        html = html.Replace(_baseUrl, "https://images.example.com");
        using var service = new RemoteImageService(new HttpClient(new LocalImages(_baseUrl)));

        Render(() => new MailHtmlView { Html = html, ImageService = service });
        Assert.Empty(_requests);

        Render(() => new MailHtmlView { Html = html, ImageService = service, AllowRemoteImages = true });
        var requested = _requests.ToList();
        Assert.Equal(1, requested.Count(path => path == "/logo.png"));
        Assert.Contains("/background.png", requested);
        Assert.DoesNotContain(requested, path => path.Contains("passwd"));
    }

    [Fact]
    public void MailHtmlView_DefaultServiceStillRefusesTheLocalNetwork()
    {
        var html = $"""<img src="{_baseUrl}/logo.png" width="10" height="10">""";
        using var service = new RemoteImageService();

        Render(() => new MailHtmlView { Html = html, ImageService = service, AllowRemoteImages = true });

        Assert.Empty(_requests);
    }

    private sealed class LocalImages(string baseUrl)
        : DelegatingHandler(PublicWebClient.CreateHandler(false, IPAddress.IsLoopback))
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            request.RequestUri = new Uri(baseUrl + request.RequestUri!.PathAndQuery);
            return base.SendAsync(request, token);
        }
    }

    public void Dispose()
    {
        _server.Stop();
        _server.Close();
    }

    // Controls must be created on the session's UI thread, where the platform is set up
    private static void Render(Func<Control> createView)
    {
        Window? window = null;
        Session.Dispatch(() =>
        {
            window = new Window { Width = 800, Height = 600, Content = createView() };
            window.Show();
        }, CancellationToken.None).GetAwaiter().GetResult();

        // Layout, painting and the renderer's background loads take a few rounds
        for (var round = 0; round < 25; round++)
        {
            Session.Dispatch(() =>
            {
                Dispatcher.UIThread.RunJobs();
                window!.CaptureRenderedFrame();
            }, CancellationToken.None).GetAwaiter().GetResult();
            Thread.Sleep(80);
        }

        Session.Dispatch(() => window!.Close(), CancellationToken.None).GetAwaiter().GetResult();
    }

    private async Task ServeAsync()
    {
        while (_server.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _server.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _requests.Enqueue(context.Request.Url!.AbsolutePath);
            context.Response.StatusCode = 404;
            context.Response.Close();
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

public sealed class TestApp : Application
{
    internal static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.StartNew(typeof(TestApp));

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

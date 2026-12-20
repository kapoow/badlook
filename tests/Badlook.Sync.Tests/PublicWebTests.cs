using System.Net;
using System.Net.Sockets;
using System.Text;
using Badlook.Core.Mail;

namespace Badlook.Sync.Tests;

/// <summary>
/// The HTTP pieces against a real local server. Tests let the client reach loopback; the default client must not.
/// </summary>
[Collection("Sync console")]
public sealed class PublicWebTests : IDisposable
{
    private readonly HttpListener _server = new();
    private readonly List<(string Method, string Path, string Body, string? Cookie, string? ContentType)> _requests = [];
    private readonly string _baseUrl;

    public PublicWebTests()
    {
        var port = FreePort();
        _baseUrl = $"http://127.0.0.1:{port}";
        _server.Prefixes.Add(_baseUrl + "/");
        _server.Start();
        _ = ServeAsync();
    }

    private static HttpClient LoopbackClient(bool followRedirects) =>
        PublicWebClient.Create(followRedirects, TimeSpan.FromSeconds(5), IPAddress.IsLoopback);

    [Fact]
    public async Task DefaultClient_RefusesTheLocalMachine()
    {
        using var client = PublicWebClient.Create(followRedirects: true, TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"{_baseUrl}/logo.png"));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://localhost:{new Uri(_baseUrl).Port}/logo.png"));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task RemoteImageService_DefaultRefusesTheLocalMachine()
    {
        using var images = new RemoteImageService();

        // The service only takes absolute http(s); the address check stops it at connect time
        Assert.Null(await images.FetchAsync($"{_baseUrl}/logo.png"));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task RemoteImageFailure_DoesNotLogTheRequestUrl()
    {
        using var images = new RemoteImageService(new HttpClient(new FailedRequest()));
        var log = await SyncConsoleCollection.CaptureAsync(async () =>
            Assert.Null(await images.FetchAsync("https://r14.example.org/image?token=r14-private")));
        Assert.Contains(nameof(HttpRequestException), log);
        Assert.DoesNotContain("r14", log);
    }

    private sealed class FailedRequest : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new HttpRequestException($"Cannot load {request.RequestUri}");
    }

    [Fact]
    public async Task RemoteImageService_FetchesImagesAndRefusesPagesAndHugeFiles()
    {
        using var images = new RemoteImageService(new HttpClient(new HttpsToLocal(_baseUrl, LoopbackHandler())));
        Assert.Null(await images.FetchAsync($"{_baseUrl}/logo.png"));
        Assert.Empty(_requests);
        Assert.Null(await images.FetchAsync("https://example.com/wrong.png"));

        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, await images.FetchAsync("https://example.com/logo.png"));
        Assert.Null(await images.FetchAsync("https://example.com/page.html"));
        Assert.Null(await images.FetchAsync("https://example.com/huge.png"));
        Assert.Null(await images.FetchAsync("https://example.com/missing.png"));
        Assert.Null(await images.FetchAsync("file:///etc/passwd"));
        Assert.All(_requests, request => Assert.Null(request.Cookie));
    }

    [Fact]
    public async Task UnsubscribeService_PostsTheOneClickBody()
    {
        using var unsubscriber = new UnsubscribeService(LoopbackClient(followRedirects: false));
        // The service insists on https; the address is swapped for the local http one underneath
        var list = new MailingList(new Uri("https://lists.example.com/u/42"), null, null);
        var local = list with { OneClickUrl = new Uri($"{_baseUrl}/u/42") };

        var refused = await unsubscriber.UnsubscribeAsync(local);
        Assert.False(refused.Succeeded);
        Assert.Empty(_requests);

        using var plain = new UnsubscribeService(new HttpClient(new HttpsToLocal(_baseUrl, LoopbackHandler())));
        var result = await plain.UnsubscribeAsync(list);

        Assert.True(result.Succeeded, result.Error);
        var request = Assert.Single(_requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/u/42", request.Path);
        Assert.Equal(MailingList.OneClickPostBody, request.Body);
        Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
        Assert.Null(request.Cookie);
    }

    [Fact]
    public async Task UnsubscribeService_ReportsRefusalsAndDoesNotFollowRedirects()
    {
        using var unsubscriber = new UnsubscribeService(new HttpClient(new HttpsToLocal(_baseUrl, LoopbackHandler())));

        var gone = await unsubscriber.UnsubscribeAsync(new MailingList(new Uri("https://lists.example.com/gone"), null, null));
        var redirect = await unsubscriber.UnsubscribeAsync(new MailingList(new Uri("https://lists.example.com/redirect"), null, null));

        Assert.False(gone.Succeeded);
        Assert.Contains("404", gone.Error);
        Assert.False(redirect.Succeeded);
        Assert.Contains("redirect", redirect.Error);
        Assert.DoesNotContain(_requests, request => request.Path == "/u/42");
    }

    // The real client's handler (no redirects, as UnsubscribeService uses it), but allowed to reach loopback
    private static HttpMessageHandler LoopbackHandler() =>
        PublicWebClient.CreateHandler(followRedirects: false, IPAddress.IsLoopback);

    /// <summary>Sends requests for https://lists.example.com to the local http server instead.</summary>
    private sealed class HttpsToLocal(string baseUrl, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri(baseUrl + request.RequestUri!.PathAndQuery);
            return base.SendAsync(request, cancellationToken);
        }
    }

    public void Dispose()
    {
        _server.Stop();
        _server.Close();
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

            using var reader = new StreamReader(context.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            lock (_requests)
            {
                _requests.Add((context.Request.HttpMethod, context.Request.Url!.AbsolutePath, body,
                    context.Request.Headers["Cookie"], context.Request.ContentType));
            }

            var response = context.Response;
            switch (context.Request.Url!.AbsolutePath)
            {
                case "/wrong.png":
                    await Write(response, "image/png", "wrong type"u8.ToArray());
                    break;
                case "/logo.png":
                    await Write(response, "image/png", new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
                    break;
                case "/page.html":
                    await Write(response, "text/html", Encoding.ASCII.GetBytes("<html>"));
                    break;
                case "/huge.png":
                    // No length announced: the limit has to hold while reading
                    response.SendChunked = true;
                    response.ContentType = "image/png";
                    var chunk = new byte[1024 * 1024];
                    try
                    {
                        for (var i = 0; i < 12; i++)
                            await response.OutputStream.WriteAsync(chunk);
                        response.Close();
                    }
                    catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
                    {
                    }

                    break;
                case "/u/42":
                    response.StatusCode = 200;
                    response.Close();
                    break;
                case "/redirect":
                    response.StatusCode = 302;
                    response.RedirectLocation = "/u/42";
                    response.Close();
                    break;
                default:
                    response.StatusCode = 404;
                    response.Close();
                    break;
            }
        }
    }

    private static async Task Write(HttpListenerResponse response, string contentType, byte[] bytes)
    {
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

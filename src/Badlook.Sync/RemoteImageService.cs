using Badlook.Core.Mail;

namespace Badlook.Sync;

/// <summary>
/// Downloads the remote images of a message the reader chose to show them for. Nothing is kept: closing the
/// message forgets them, and the next message starts blocked again.
/// </summary>
public sealed class RemoteImageService : IDisposable
{
    public const long MaxImageBytes = 10 * 1024 * 1024;

    // A newsletter can have dozens of images; a few at a time keeps the reader responsive
    private readonly SemaphoreSlim _concurrency = new(6);
    private readonly HttpClient _client;

    public RemoteImageService(HttpClient? client = null)
    {
        _client = client ?? PublicWebClient.Create(followRedirects: true, TimeSpan.FromSeconds(20));
    }

    /// <summary>
    /// The image's bytes, or null when it is not an allowed address, fails to load, is too large, or is
    /// obviously not an image (a web page where an image should be).
    /// </summary>
    public async Task<byte[]?> FetchAsync(string source, CancellationToken cancellationToken = default,
        ImageDownloadBudget? budget = null)
    {
        if (!RemoteContent.MayLoadRemoteImage(source) || new Uri(source).Scheme != Uri.UriSchemeHttps)
            return null;

        await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            using var request = new HttpRequestMessage(HttpMethod.Get, source);
            request.Headers.Accept.ParseAdd("image/*");
            using var response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return null;

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType != null && (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                                      || mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)))
                return null;

            if (response.Content.Headers.ContentLength > MaxImageBytes)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var bytes = await ReadLimitedAsync(stream, deadline.Token, budget).ConfigureAwait(false);
            return bytes != null && RasterImage.MediaType(bytes) is { } actual &&
                   string.Equals(mediaType, actual, StringComparison.OrdinalIgnoreCase) ? bytes : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine($"Remote image not loaded ({ex.GetType().Name}).");
            return null;
        }
        finally
        {
            _concurrency.Release();
        }
    }

    // A missing or false Content-Length must not let a server stream without end
    private static async Task<byte[]?> ReadLimitedAsync(Stream stream, CancellationToken cancellationToken, ImageDownloadBudget? budget)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxImageBytes || budget?.TryConsume(read) == false)
                return null;

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    public void Dispose()
    {
        _client.Dispose();
        _concurrency.Dispose();
    }
}

/// <summary>One allowance shared by concurrent image requests for the same message.</summary>
public sealed class ImageDownloadBudget
{
    private long _remaining = 24 * 1024 * 1024;

    internal bool TryConsume(int bytes) => Interlocked.Add(ref _remaining, -bytes) >= 0;
}

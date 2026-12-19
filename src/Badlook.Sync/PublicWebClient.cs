using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Badlook.Core.Mail;

namespace Badlook.Sync;

/// <summary>
/// The HTTP client for addresses that come from mail (remote images, unsubscribe requests). It connects only to
/// public internet addresses (<see cref="RemoteContent.IsPublicAddress"/>), checked on the address it actually
/// connects to, so a redirect or a DNS answer can't steer it into the local network either. It sends no cookies,
/// no credentials and no referrer, and uses no proxy (a proxy would make the address check meaningless).
/// </summary>
public static class PublicWebClient
{
    /// <param name="allowAddress">Which addresses may be connected to; tests widen it to reach a local server.</param>
    public static HttpClient Create(
        bool followRedirects,
        TimeSpan timeout,
        Func<IPAddress, bool>? allowAddress = null)
    {
        var client = new HttpClient(CreateHandler(followRedirects, allowAddress)) { Timeout = timeout };

        // Some image hosts refuse requests without a user agent; this one says nothing about the reader
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Mozilla", "5.0"));
        return client;
    }

    /// <inheritdoc cref="Create"/>
    public static SocketsHttpHandler CreateHandler(bool followRedirects, Func<IPAddress, bool>? allowAddress = null)
    {
        allowAddress ??= RemoteContent.IsPublicAddress;

        return new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            AllowAutoRedirect = followRedirects,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = (context, cancellationToken) => ConnectAsync(context, allowAddress, cancellationToken),
        };
    }

    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        Func<IPAddress, bool> allowAddress,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);

        var allowed = addresses.Where(allowAddress).ToList();
        if (allowed.Count == 0)
            throw new HttpRequestException($"{host} is not on the public internet; mail may not make Badlook connect to it.");

        Exception? lastError = null;
        foreach (var address in allowed)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException($"Could not connect to {host}.", lastError);
    }
}

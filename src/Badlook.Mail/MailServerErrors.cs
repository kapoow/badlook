using System.Net.Sockets;
using Badlook.Core.Mail;
using MailKit;
using MailKit.Security;

namespace Badlook.Mail;

internal static class MailServerErrors
{
    /// <summary>
    /// Runs a connect/login step, turning MailKit and socket errors into <see cref="MailServerException"/>
    /// with a message people can act on.
    /// </summary>
    public static async Task RunAsync(string host, int port, Func<Task> connect)
    {
        try
        {
            await connect();
        }
        catch (Exception ex) when (Translate(ex, host, port) is { } translated)
        {
            throw translated;
        }
    }

    private static MailServerException? Translate(Exception ex, string host, int port)
    {
        return ex switch
        {
            OperationCanceledException => null,
            AuthenticationException => new(MailServerErrorKind.AuthenticationFailed,
                "The server didn't accept the username or password.", ex),
            SslHandshakeException => new(MailServerErrorKind.SecurityFailed,
                $"A secure connection to {host}:{port} could not be set up. Check the port and security setting.", ex),
            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } => new(
                MailServerErrorKind.HostNotFound, $"The server {host} could not be found.", ex),
            SocketException or IOException or ServiceNotConnectedException or ProtocolException => new(
                MailServerErrorKind.ConnectionFailed, $"Could not connect to {host}:{port}. Check the server settings and connection.", ex),
            NotSupportedException when ex.Message.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase) => new(
                MailServerErrorKind.SecurityFailed, $"{host}:{port} doesn't offer STARTTLS. Try SSL/TLS instead.", ex),
            _ => null,
        };
    }

    /// <summary>
    /// True: TLS from the start. False: STARTTLS, and the connection fails rather than continuing unencrypted.
    /// </summary>
    public static SecureSocketOptions SecurityOptions(bool useSsl) =>
        useSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
}

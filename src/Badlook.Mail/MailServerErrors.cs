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
    public static async Task RunAsync(Func<Task> connect)
    {
        try
        {
            await connect();
        }
        catch (Exception ex) when (Translate(ex) is { } translated)
        {
            throw translated;
        }
    }

    private static MailServerException? Translate(Exception ex)
    {
        return ex switch
        {
            OperationCanceledException => null,
            AuthenticationException => new(MailServerErrorKind.AuthenticationFailed, ex),
            SslHandshakeException => new(MailServerErrorKind.SecurityFailed, ex),
            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } => new(
                MailServerErrorKind.HostNotFound, ex),
            SocketException or IOException or ServiceNotConnectedException or ProtocolException => new(
                MailServerErrorKind.ConnectionFailed, ex),
            NotSupportedException when ex.Message.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase) => new(
                MailServerErrorKind.SecurityFailed, ex),
            _ => null,
        };
    }

    /// <summary>
    /// True: TLS from the start. False: STARTTLS, and the connection fails rather than continuing unencrypted.
    /// </summary>
    public static SecureSocketOptions SecurityOptions(bool useSsl) =>
        useSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
}

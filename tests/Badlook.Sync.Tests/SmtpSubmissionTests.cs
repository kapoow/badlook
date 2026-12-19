using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Mail;
using Badlook.Mail.Smtp;
using MailKit.Net.Smtp;

namespace Badlook.Sync.Tests;

public sealed class SmtpSubmissionTests
{
    [Theory]
    [InlineData("accepted")]
    [InlineData("blind-only")]
    [InlineData("lost")]
    [InlineData("rejected")]
    [InlineData("cancelled")]
    public async Task SubmissionDependsOnDataReplyNotQuit(string outcome)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var send = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        // Windows Schannel requires an imported key. Dispose releases the temporary container.
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null);
        var path = Path.GetTempFileName();
        ServerCertificatePolicy policy;
        try
        {
            await File.WriteAllTextAsync(path, cert.ExportCertificatePem(), timeout.Token);
            policy = ServerCertificatePolicy.AlsoTrusting(path);
        }
        finally
        {
            File.Delete(path);
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var account = new MailAccount(Guid.NewGuid(), "Test", new EmailAddress("sender@example.test"),
            "127.0.0.1", 993, true, "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, true);
        var message = new OutgoingMailMessage(account.EmailAddress,
            outcome == "blind-only" ? [] : [new EmailAddress("to@example.test")],
            outcome == "blind-only" ? [] : [new EmailAddress("cc@example.test")], [new EmailAddress("hidden@example.test")], "Submission test", "Hello");
        var server = RespondAsync(listener, cert, outcome, send, timeout.Token);
        var submission = new SmtpMailSender(policy).SendAsync(account, new AccountCredentials("test", "test"), message, send.Token);
        var error = await Record.ExceptionAsync(async () => { await submission; });
        var wire = await server;
        Assert.DoesNotContain("hidden@example.test", wire, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Bcc:", wire, StringComparison.OrdinalIgnoreCase);
        Assert.False(listener.Pending());
        switch (outcome)
        {
            case "blind-only":
            case "accepted":
                Assert.Null(error);
                var archive = Encoding.UTF8.GetString(await submission);
                Assert.Contains("hidden@example.test", archive);
                Assert.Contains(archive.Split('\n').Single(line => line.StartsWith("Message-Id:",
                    StringComparison.OrdinalIgnoreCase)).Trim(), wire);
                break;
            case "rejected":
                Assert.IsType<SmtpCommandException>(error);
                break;
            default:
                Assert.IsType<SubmissionUncertainException>(error);
                break;
        }
    }

    private static async Task<string> RespondAsync(TcpListener listener, X509Certificate2 certificate,
        string outcome, CancellationTokenSource send, CancellationToken token)
    {
        using var socket = await listener.AcceptTcpClientAsync(token);
        await using var tls = new SslStream(socket.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
        using var reader = new StreamReader(tls);
        await using var writer = new StreamWriter(tls, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 test.example ESMTP");
        var data = new StringBuilder();
        var recipients = new List<string>();
        while (await reader.ReadLineAsync(token) is { } line)
        {
            switch (line.Split(' ')[0])
            {
                case "EHLO": await writer.WriteLineAsync("250-test.example\r\n250 AUTH PLAIN"); break;
                case "AUTH": await writer.WriteLineAsync("235 authenticated"); break;
                case "MAIL": await writer.WriteLineAsync("250 sender ok"); break;
                case "RCPT":
                    recipients.Add(line);
                    await writer.WriteLineAsync("250 recipient ok");
                    break;
                case "DATA":
                    Assert.Equal(outcome == "blind-only" ? 1 : 3, recipients.Count);
                    Assert.Contains(recipients, command => command.Contains("<hidden@example.test>"));
                    if (outcome != "blind-only")
                    {
                        Assert.Contains(recipients, command => command.Contains("<to@example.test>"));
                        Assert.Contains(recipients, command => command.Contains("<cc@example.test>"));
                    }
                    await writer.WriteLineAsync("354 proceed");
                    while (await reader.ReadLineAsync(token) is { } body && body != ".")
                        data.AppendLine(body);
                    Assert.Contains("Hello", data.ToString());
                    // Drop the transport before QUIT in all cases.
                    if (outcome is "accepted" or "blind-only") await writer.WriteLineAsync("250 accepted");
                    if (outcome == "rejected") await writer.WriteLineAsync("550 rejected");
                    if (outcome == "cancelled") await send.CancelAsync();
                    return data.ToString();
                default: throw new InvalidOperationException("Unexpected SMTP command.");
            }
        }
        throw new EndOfStreamException("No message received.");
    }
}

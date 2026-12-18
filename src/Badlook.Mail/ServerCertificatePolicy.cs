using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailKit;

namespace Badlook.Mail;

/// <summary>
/// How server TLS certificates are checked. By default MailKit's normal validation applies.
/// For development, one specific self-signed certificate (the local test mail server's) can be
/// trusted as well: it must match byte for byte, and the host name is still checked.
/// Never "accept any certificate".
/// </summary>
public sealed class ServerCertificatePolicy
{
    private readonly byte[]? _trustedCertificateHash;

    private ServerCertificatePolicy(byte[]? trustedCertificateHash)
    {
        _trustedCertificateHash = trustedCertificateHash;
    }

    public static ServerCertificatePolicy Default { get; } = new(null);

    /// <summary>Also trusts the certificate in a PEM file, e.g. tools/testmail/docker-data/ssl/cert.pem.</summary>
    public static ServerCertificatePolicy AlsoTrusting(string certificatePemPath)
    {
        using var certificate = X509Certificate2.CreateFromPem(File.ReadAllText(certificatePemPath));
        return new ServerCertificatePolicy(certificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    internal void ApplyTo(IMailService client)
    {
        if (_trustedCertificateHash != null)
        {
            client.ServerCertificateValidationCallback = Validate;
        }
    }

    private bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
            return true;

        // Only an untrusted chain is forgiven, and only for exactly this certificate: a wrong host name still fails
        return errors == SslPolicyErrors.RemoteCertificateChainErrors
               && certificate != null
               && CryptographicOperations.FixedTimeEquals(
                   certificate.GetCertHash(HashAlgorithmName.SHA256), _trustedCertificateHash);
    }
}

namespace Badlook.Core.Mail;

public enum MailServerErrorKind
{
    /// <summary>The server name doesn't resolve.</summary>
    HostNotFound,

    /// <summary>Nothing answered, or the connection was refused or dropped.</summary>
    ConnectionFailed,

    /// <summary>The encrypted connection could not be set up (wrong port/security, bad certificate).</summary>
    SecurityFailed,

    /// <summary>The server rejected the username or password.</summary>
    AuthenticationFailed,
}

/// <summary>
/// Only the error kind determines the user-facing text. Server replies stay in the inner exception.
/// </summary>
public sealed class MailServerException(MailServerErrorKind kind, Exception? innerException = null)
    : Exception(kind switch
    {
        MailServerErrorKind.AuthenticationFailed => "Authentication failed. Check the username and password.",
        MailServerErrorKind.HostNotFound => "The server could not be found. Check the server name.",
        MailServerErrorKind.SecurityFailed => "Could not establish a secure connection. Check the port and TLS settings.",
        _ => "Could not connect. Check the server settings and connection."
    }, innerException)
{
    public MailServerErrorKind Kind { get; } = kind;
}

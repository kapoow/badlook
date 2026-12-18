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
/// Connecting or logging in to a mail server failed. <see cref="Exception.Message"/> is written for people.
/// </summary>
public sealed class MailServerException(MailServerErrorKind kind, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public MailServerErrorKind Kind { get; } = kind;
}

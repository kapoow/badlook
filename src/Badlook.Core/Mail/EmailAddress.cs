using System.Diagnostics.CodeAnalysis;

namespace Badlook.Core.Mail;

public sealed class EmailAddress : IEquatable<EmailAddress>
{
    public static EmailAddress UnknownSender { get; } = new("unknown@badlook.invalid", "Unknown");

    // Older databases used a routable placeholder.
    public bool IsUnknownSender => Equals(UnknownSender)
        || (NormalizedAddress == "unknown@unknown.com" && DisplayName == "Unknown");

    public EmailAddress(string address, string? displayName = null)
    {
        Address = NormalizeAddress(address);
        DisplayName = NormalizeDisplayName(displayName);
        NormalizedAddress = Address.ToLowerInvariant();
    }

    public string Address { get; }

    public string NormalizedAddress { get; }

    public string? DisplayName { get; }

    public static bool TryCreate(
        string? address,
        string? displayName,
        [NotNullWhen(true)] out EmailAddress? emailAddress)
    {
        try
        {
            emailAddress = new EmailAddress(address ?? string.Empty, displayName);
            return true;
        }
        catch (ArgumentException)
        {
            emailAddress = null;
            return false;
        }
    }

    public bool Equals(EmailAddress? other)
    {
        return other is not null
            && string.Equals(NormalizedAddress, other.NormalizedAddress, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as EmailAddress);
    }

    public override int GetHashCode()
    {
        return StringComparer.Ordinal.GetHashCode(NormalizedAddress);
    }

    public override string ToString()
    {
        return string.IsNullOrWhiteSpace(DisplayName)
            ? Address
            : $"{DisplayName} <{Address}>";
    }

    private static string NormalizeAddress(string address)
    {
        ArgumentNullException.ThrowIfNull(address);

        var trimmed = address.Trim();

        if (trimmed.Length == 0)
        {
            throw new ArgumentException("Email address cannot be empty.", nameof(address));
        }

        var atIndex = trimmed.IndexOf('@');
        if (atIndex <= 0 || atIndex != trimmed.LastIndexOf('@') || atIndex == trimmed.Length - 1)
        {
            throw new ArgumentException("Email address must contain a single local part and domain.", nameof(address));
        }

        if (trimmed.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("Email address cannot contain whitespace.", nameof(address));
        }

        return trimmed;
    }

    private static string? NormalizeDisplayName(string? displayName)
    {
        var trimmed = displayName?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}

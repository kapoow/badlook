using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Badlook.Core.Mail;

/// <summary>
/// Parses and formats comma- or semicolon-separated address lists such as
/// <c>"Doe, Jane" &lt;jane@example.com&gt;, bob@example.com</c>.
/// </summary>
public static class EmailAddressList
{
    public static bool TryParse(
        string? input,
        out IReadOnlyList<EmailAddress> addresses,
        out string? error)
    {
        var parsed = new List<EmailAddress>();
        addresses = parsed;
        error = null;

        foreach (var token in Split(input ?? string.Empty))
        {
            var trimmed = token.Trim();
            if (trimmed.Length == 0)
                continue;

            if (!TryParseOne(trimmed, out var emailAddress))
            {
                error = $"\"{trimmed}\" is not a valid email address.";
                return false;
            }

            parsed.Add(emailAddress);
        }

        return true;
    }

    /// <summary>
    /// The valid addresses in the input, skipping anything that isn't one yet (for drafts).
    /// </summary>
    public static IReadOnlyList<EmailAddress> ParseValid(string? input)
    {
        var parsed = new List<EmailAddress>();
        foreach (var token in Split(input ?? string.Empty))
        {
            var trimmed = token.Trim();
            if (trimmed.Length > 0 && TryParseOne(trimmed, out var emailAddress))
            {
                parsed.Add(emailAddress);
            }
        }

        return parsed;
    }

    private static bool TryParseOne(string trimmed, [NotNullWhen(true)] out EmailAddress? emailAddress)
    {
        string? displayName = null;
        var address = trimmed;

        var openBracket = trimmed.LastIndexOf('<');
        if (openBracket >= 0 && trimmed.EndsWith('>'))
        {
            address = trimmed[(openBracket + 1)..^1];
            displayName = Unquote(trimmed[..openBracket].Trim());
        }

        return EmailAddress.TryCreate(address, displayName, out emailAddress);
    }

    public static string Format(IEnumerable<EmailAddress>? addresses)
    {
        return string.Join(", ", (addresses ?? []).Select(FormatOne));
    }

    private static string FormatOne(EmailAddress address)
    {
        if (string.IsNullOrWhiteSpace(address.DisplayName))
            return address.Address;

        var name = address.DisplayName;
        if (name.IndexOfAny([',', ';', '"', '<', '>', '@']) >= 0)
        {
            name = "\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        return $"{name} <{address.Address}>";
    }

    private static IEnumerable<string> Split(string input)
    {
        var current = new StringBuilder();
        var inQuotes = false;
        var inBrackets = false;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];

            if (inQuotes && c == '\\' && i + 1 < input.Length)
            {
                current.Append(c).Append(input[++i]);
                continue;
            }

            switch (c)
            {
                case '"':
                    inQuotes = !inQuotes;
                    break;
                case '<' when !inQuotes:
                    inBrackets = true;
                    break;
                case '>' when !inQuotes:
                    inBrackets = false;
                    break;
                case ',' or ';' when !inQuotes && !inBrackets:
                    yield return current.ToString();
                    current.Clear();
                    continue;
            }

            current.Append(c);
        }

        yield return current.ToString();
    }

    private static string? Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        }

        return value.Length == 0 ? null : value;
    }
}

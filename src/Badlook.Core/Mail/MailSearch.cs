using System.Globalization;
using System.Text;

namespace Badlook.Core.Mail;

public sealed record SearchTerm(string Field, string Value, bool Exclude);

public sealed record SearchCursor(DateTimeOffset Date, Guid Id);

/// <summary>Space-separated conditions are ANDed. Quotes keep phrases together.</summary>
public sealed record MailSearch(IReadOnlyList<SearchTerm> Terms)
{
    public static MailSearch Parse(string input, DateOnly? today = null)
    {
        if (input.Length > 1024 || input.Contains('\0'))
            throw new FormatException("Use a shorter search (up to 1024 characters).");

        var terms = new List<SearchTerm>();
        foreach (var token in Tokens(input))
        {
            var exclude = token.StartsWith('-') && token.Length > 1;
            var text = exclude ? token[1..] : token;
            var colon = text.IndexOf(':');
            var field = colon > 0 ? text[..colon].ToLowerInvariant() : "";
            field = field switch
            {
                "folder" or "label" => "in",
                "since" => "after",
                "from" or "to" or "cc" or "bcc" or "subject" or "body" or "in" or "account"
                    or "filename" or "is" or "has" or "before" or "after" or "on" or "older_than" or "newer_than" => field,
                _ => ""
            };
            var value = field == "" ? text : text[(colon + 1)..];
            if (string.IsNullOrWhiteSpace(value))
                throw new FormatException($"Enter a value after {field}:");

            if (field is "is" or "has")
                value = value.ToLowerInvariant();
            if (field == "has" && value is not ("attachment" or "attachments"))
                throw new FormatException("Use has:attachment to find messages with files.");
            if (field == "is" && value is not ("read" or "unread" or "flagged" or "starred" or "unflagged" or "draft"))
                throw new FormatException("Try is:unread, is:read, is:flagged, is:unflagged or is:draft.");
            if (field is "older_than" or "newer_than")
            {
                var day = today ?? DateOnly.FromDateTime(DateTime.Today);
                if (!int.TryParse(value.AsSpan(0, value.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture,
                        out var count) || count <= 0)
                    throw new FormatException($"Try {field}:7d, {field}:3m or {field}:1y.");
                try
                {
                    var cutoff = char.ToLowerInvariant(value[^1]) switch
                    {
                        'd' => day.AddDays(-count),
                        'm' => day.AddMonths(-count),
                        'y' => day.AddYears(-count),
                        _ => throw new FormatException("Use d for days, m for months or y for years.")
                    };
                    field = field == "older_than" ? "before" : "after";
                    value = cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                catch (ArgumentOutOfRangeException)
                {
                    throw new FormatException("Use a shorter date range.");
                }
            }
            if (field is "before" or "after" or "on")
            {
                if (!DateOnly.TryParseExact(value.Replace('/', '-'), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date) || date == DateOnly.MaxValue)
                    throw new FormatException($"Use a date like {field}:2026-01-31.");
                value = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            terms.Add(new(field, value, exclude));
            if (terms.Count > 32)
                throw new FormatException("Use up to 32 search terms.");
        }
        if (terms.Count == 0)
            throw new FormatException("Enter a search term.");
        return new(terms);
    }

    private static IEnumerable<string> Tokens(string input)
    {
        var token = new StringBuilder();
        var quoted = false;
        foreach (var c in input)
        {
            if (c == '"')
                quoted = !quoted;
            else if (!quoted && char.IsWhiteSpace(c))
            {
                if (token.Length == 0) continue;
                yield return token.ToString();
                token.Clear();
            }
            else
                token.Append(c);
        }
        if (quoted)
            throw new FormatException("Close the quotation mark to search for a phrase.");
        if (token.Length > 0)
            yield return token.ToString();
    }
}

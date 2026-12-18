using System.Globalization;
using System.Text;
using Badlook.Core.Mail;

namespace Badlook.Storage.Repositories;

public sealed partial class SqliteMailMessageRepository
{
    public async Task<IReadOnlyList<MailMessage>> SearchAsync(MailSearch query, int limit, SearchCursor? before = null,
        CancellationToken cancellationToken = default)
    {
        ValidatePage(limit, 0);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        connection.CreateCollation("MAIL_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
        connection.CreateFunction<string?, string, bool>("contains_ci",
            (text, value) => text?.Contains(value, StringComparison.OrdinalIgnoreCase) == true);
        await using var command = connection.CreateCommand();
        string Parameter(object value)
        {
            var name = "$p" + command.Parameters.Count;
            AddParameter(command, name, value);
            return name;
        }

        string Utc(DateTimeOffset date) => Parameter(date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

        string Condition(SearchTerm term)
        {
            var value = term.Value;
            switch (term.Field)
            {
                case "from" when value.Equals("me", StringComparison.OrdinalIgnoreCase):
                    return "messages.from_address = accounts.email_address COLLATE NOCASE";
                case "to" or "cc" or "bcc" when value.Equals("me", StringComparison.OrdinalIgnoreCase):
                    return $"EXISTS (SELECT 1 FROM json_each(messages.{term.Field}_addresses) WHERE json_extract(value, '$.address') = accounts.email_address COLLATE NOCASE)";
                case "account":
                    var account = Parameter(value);
                    return $"contains_ci(accounts.email_address, {account}) OR contains_ci(accounts.display_name, {account})";
                case "in":
                    if (value.Equals("anywhere", StringComparison.OrdinalIgnoreCase))
                        return "1";
                    var folder = Parameter(value);
                    var role = value.ToLowerInvariant() switch
                    {
                        "junk" => MailFolderRole.Spam,
                        "bin" => MailFolderRole.Trash,
                        _ => Enum.TryParse<MailFolderRole>(value, true, out var parsed) ? parsed : MailFolderRole.Unknown
                    };
                    var names = $"folders.name = {folder} COLLATE MAIL_NOCASE OR folders.full_name = {folder} COLLATE MAIL_NOCASE";
                    return role == MailFolderRole.Unknown ? names : $"folders.role = {(int)role} OR {names}";
                case "has":
                    return "messages.has_attachments = 1";
                case "filename":
                    return $"EXISTS (SELECT 1 FROM attachments a WHERE a.message_id = messages.id AND contains_ci(a.file_name, {Parameter(value)}))";
                case "is":
                    return value switch
                    {
                        "read" => "messages.is_read = 1",
                        "unread" => "messages.is_read = 0",
                        "flagged" or "starred" => "messages.is_flagged = 1",
                        "unflagged" => "messages.is_flagged = 0",
                        "draft" => $"folders.role = {(int)MailFolderRole.Drafts}",
                        _ => throw new ArgumentException("Unknown message state.")
                    };
                case "after":
                case "before":
                case "on":
                    // Each local midnight has its own offset on daylight-saving transitions.
                    var day = DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var start = Utc(day);
                    return term.Field switch
                    {
                        "after" => $"messages.date >= {start}",
                        "before" => $"messages.date < {start}",
                        _ => $"messages.date >= {start} AND messages.date < {Utc(day.AddDays(1))}"
                    };
            }

            var column = term.Field switch
            {
                "from" => "sender",
                "to" => "recipients",
                "cc" => "copied",
                "bcc" => "blind",
                "subject" => "subject",
                "body" => "body",
                _ => null
            };
            // FTS syntax is generated here. User input is always a literal phrase.
            if (value.EnumerateRunes().Count() >= 3)
            {
                var phrase = (column == null ? "" : column + " : ") + "\"" + value.Replace("\"", "\"\"") + "\"";
                return $"k.id IN (SELECT rowid FROM mail_search WHERE mail_search MATCH {Parameter(phrase)})";
            }

            // Trigrams cannot represent one- or two-character names.
            var needle = Parameter(value);
            string[] columns = column == null ? ["sender", "recipients", "copied", "blind", "subject", "body"] : [column];
            var match = string.Join(" OR ", columns.Select(c => $"contains_ci(s.{c}, {needle})"));
            return $"EXISTS (SELECT 1 FROM mail_search s WHERE s.rowid = k.id AND ({match}))";
        }

        var sql = new StringBuilder(MessageSelectSql).AppendLine().AppendLine("""
            JOIN search_keys k ON k.message_id = messages.id
            JOIN folders ON folders.id = messages.folder_id
            JOIN accounts ON accounts.id = messages.account_id
            WHERE NOT EXISTS (SELECT 1 FROM pending_message_moves WHERE message_id = messages.id)
            """);
        foreach (var term in query.Terms)
            sql.AppendLine($"AND {(term.Exclude ? "NOT " : "")}({Condition(term)})");
        if (before != null)
            sql.AppendLine($"AND (messages.date, messages.id) < ({Utc(before.Date)}, {Parameter(ToSqliteId(before.Id))})");
        sql.AppendLine($"ORDER BY messages.date DESC, messages.id DESC LIMIT {Parameter(limit)}");
        command.CommandText = sql.ToString();
        return await ReadMessagesAsync(command, cancellationToken).ConfigureAwait(false);
    }
}

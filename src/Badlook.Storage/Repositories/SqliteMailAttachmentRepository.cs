using Badlook.Core.Mail;
using Microsoft.Data.Sqlite;

namespace Badlook.Storage.Repositories;

public sealed class SqliteMailAttachmentRepository : SqliteRepositoryBase, IMailAttachmentRepository
{
    public SqliteMailAttachmentRepository(string databasePath)
        : base(databasePath)
    {
    }

    public async Task<IReadOnlyList<MailAttachment>> ListByMessageAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, message_id, position, file_name, content_type, size
            FROM attachments
            WHERE message_id = $message_id
            ORDER BY position;
            """;
        AddParameter(command, "$message_id", ToSqliteId(messageId));

        var attachments = new List<MailAttachment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            attachments.Add(new MailAttachment(
                GetGuid(reader, "id"),
                GetGuid(reader, "message_id"),
                reader.GetInt32(reader.GetOrdinal("position")),
                reader.GetString(reader.GetOrdinal("file_name")),
                reader.GetString(reader.GetOrdinal("content_type")),
                reader.GetInt64(reader.GetOrdinal("size"))));
        }

        return attachments;
    }

    public async Task<byte[]?> GetContentAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT content FROM attachments WHERE id = $id;";
        AddParameter(command, "$id", ToSqliteId(attachmentId));

        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[];
    }

    public async Task ReplaceForMessageAsync(
        Guid messageId,
        IReadOnlyList<AttachmentData> attachments,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction();

        await ReplaceAsync(connection, transaction, messageId, attachments, cancellationToken);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task ReplaceAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid messageId, IReadOnlyList<AttachmentData> attachments, CancellationToken cancellationToken)
    {
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM attachments WHERE message_id = $message_id;";
            AddParameter(delete, "$message_id", ToSqliteId(messageId));
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        for (var position = 0; position < attachments.Count; position++)
        {
            var attachment = attachments[position];
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO attachments (id, message_id, position, file_name, content_type, size, content)
                VALUES ($id, $message_id, $position, $file_name, $content_type, $size, $content);
                """;
            AddParameter(insert, "$id", ToSqliteId(attachment.Id));
            AddParameter(insert, "$message_id", ToSqliteId(messageId));
            AddParameter(insert, "$position", position);
            AddParameter(insert, "$file_name", attachment.FileName);
            AddParameter(insert, "$content_type", attachment.ContentType);
            AddParameter(insert, "$size", attachment.Size);
            insert.Parameters.Add("$content", SqliteType.Blob).Value = attachment.Content;
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

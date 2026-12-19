using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Repositories;

namespace Badlook.Storage.Database;

public sealed class LocalMailDatabase
{
    public LocalMailDatabase(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        DatabasePath = databasePath;
        Accounts = new SqliteAccountRepository(databasePath);
        Folders = new SqliteMailFolderRepository(databasePath);
        Messages = new SqliteMailMessageRepository(databasePath);
        PendingFlagChanges = new SqlitePendingFlagChangeRepository(databasePath);
        Drafts = new SqliteDraftRepository(databasePath);
        Attachments = new SqliteMailAttachmentRepository(databasePath);
        PendingMoves = new SqlitePendingMessageMoveRepository(databasePath);
    }

    public string DatabasePath { get; }

    public IAccountRepository Accounts { get; }

    public IMailFolderRepository Folders { get; }

    public IMailMessageRepository Messages { get; }

    public IPendingFlagChangeRepository PendingFlagChanges { get; }

    public IDraftRepository Drafts { get; }

    public IMailAttachmentRepository Attachments { get; }

    public IPendingMessageMoveRepository PendingMoves { get; }

    public static string GetDefaultDatabasePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var baseDirectory = string.IsNullOrWhiteSpace(localAppData)
            ? AppContext.BaseDirectory
            : localAppData;

        return Path.Combine(baseDirectory, "Badlook", "badlook.sqlite");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(directory);
            else
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // SQLite derives WAL and shared-memory permissions from the database file.
        // Set the creation mode even when the caller supplied an existing directory.
        if (!OperatingSystem.IsWindows() && !File.Exists(DatabasePath) && DatabasePath != ":memory:")
        {
            using var file = new FileStream(DatabasePath, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.Write,
                Share = FileShare.ReadWrite,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        }

        var initializer = new SqliteDatabaseInitializer(DatabasePath);
        await initializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
    }
}

// Renders Badlook's main window off-screen (Avalonia headless + Skia) and saves PNGs.
//
// Usage: dotnet run --project tools/Badlook.Screenshots -- [--out <dir>] [--unread] [--demo] [state...]
//   states: unified (default), folder, search, compose, reply, drafts, overflow, expanded, discard, draftsfolder, draftattachments, attachments, settings, removeaccount, account, accountfolders, welcome, actions,
//           notices (remote images and mailing list), unsubscribe (its confirmation), pending (queued changes)
//   --demo    use fictional mail and default settings for shareable screenshots
//   --unread  marks a few recent messages unread first, to show unread styling
//
// Works on a copy of the local database and never loads .env, so nothing is synced
// and no read/unread change reaches a mail server. Settings are read but never saved, and no
// passwords are available (the system keyring is never asked), so nothing can log in.
// The compose editor is a native web view, which can't render headless; drafts show plain text instead.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Badlook.Core.Settings;
using Badlook.Storage.Database;
using Badlook.Storage.Settings;
using Badlook.UI;
using Badlook.UI.Services;
using Badlook.UI.ViewModels;
using Badlook.UI.Views;
using Microsoft.Data.Sqlite;

var outDir = "screenshots";
var markUnread = false;
var demo = false;
var states = new List<string>();

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out" when i + 1 < args.Length:
            outDir = args[++i];
            break;
        case "--demo":
            demo = true;
            break;
        case "--unread":
            markUnread = true;
            break;
        default:
            states.Add(args[i]);
            break;
    }
}

if (states.Count == 0)
{
    states.Add("unified");
}

Directory.CreateDirectory(outDir);

// Headless rendering has no native windows, so drafts show the plain-text editor
Badlook.UI.Views.Editor.HtmlEditor.UsePlainTextEditor = true;

// Never sync from here, even if the shell or settings ask for it
Environment.SetEnvironmentVariable("BADLOOK_SYNC_ON_STARTUP", null);
var settings = demo ? new AppSettings() : await new JsonAppSettingsStore(AppDataPaths.SettingsPath).LoadAsync();
var settingsStore = new ReadOnlySettingsStore(settings with { SyncIntervalMinutes = 0 });

var databasePath = Path.Combine(Path.GetTempPath(), $"badlook-screenshots-{Guid.NewGuid():N}.sqlite");
var emptyDatabasePath = Path.Combine(Path.GetTempPath(), $"badlook-screenshots-{Guid.NewGuid():N}.sqlite");

try
{
    if (demo)
    {
        await DemoMailbox.CreateAsync(databasePath);
    }
    else
    {
        var sourceDatabase = AppDataPaths.DatabasePath;
        if (!File.Exists(sourceDatabase))
        {
            Console.Error.WriteLine($"No local database at {sourceDatabase}. Run the app once first.");
            return 1;
        }

        // The backup API includes changes still in the -wal file (a plain file copy would miss them while the
        // app is running or after it was killed), and only reads the source
        using (var source = new SqliteConnection($"Data Source={sourceDatabase};Mode=ReadOnly;Pooling=False"))
        using (var copy = new SqliteConnection($"Data Source={databasePath};Pooling=False"))
        {
            source.Open();
            copy.Open();
            source.BackupDatabase(copy);
        }
    }

    if (markUnread)
    {
        MarkRecentMessagesUnread(databasePath);
    }

    if (states.Contains("attachments"))
    {
        // The copy may predate the attachments tables
        await new SqliteDatabaseInitializer(databasePath).InitializeAsync();
        AddSampleAttachments(databasePath);
    }

    using var session = HeadlessUnitTestSession.StartNew(typeof(ScreenshotApp));

    // The session waits on this delegate synchronously, so the dispatcher is pumped by hand
    session.Dispatch(() =>
    {
        foreach (var state in states)
        {
            // The welcome screen needs a database without accounts
            Render(state, state == "welcome" ? emptyDatabasePath : databasePath, settingsStore, outDir, demo);
        }
    }, CancellationToken.None).GetAwaiter().GetResult();
}
finally
{
    SqliteConnection.ClearAllPools();
    foreach (var path in new[] { databasePath, emptyDatabasePath })
    {
        foreach (var file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*"))
        {
            File.Delete(file);
        }
    }
}

return 0;

static void Render(string state, string databasePath, IAppSettingsStore settingsStore, string outDir, bool demo)
{
    var viewModel = new MainWindowViewModel();
    var window = new MainWindow { DataContext = viewModel, Width = 1300, Height = demo ? 792 : 820 };
    window.Show();

    var data = Task.Run(() => new ApplicationBootstrapper(databasePath, settingsStore, new NoCredentialStore()).LoadMainWindowDataAsync()).GetAwaiter().GetResult();
    viewModel.ApplyLoadedData(data);
    Settle(() => !viewModel.IsLoading && (viewModel.Messages.Count > 0 || viewModel.ShowWelcome));

    switch (state)
    {
        case "pending":
        {
            var message = viewModel.Messages.First();
            viewModel.ArchiveCommand.Execute(message);
            Settle(() => !viewModel.Messages.Contains(message));
            var button = window.FindControl<Button>("QueueButton")!;
            button.Flyout!.ShowAt(button);
            Settle(() => viewModel.PendingRows.Count > 0);
            if (!viewModel.PendingRows.Any(row => row.CanCancel))
                throw new InvalidOperationException("Queued move missing from pending changes.");
            break;
        }
        case "unified":
            break;
        case "folder":
            viewModel.SelectedFolder = viewModel.Folders.First(folder => folder.Kind == SidebarItemKind.Folder);
            Settle(() => false, 800);
            break;
        case "search":
            viewModel.SearchText = "in:inbox before:2026-12-01";
            var searching = viewModel.SearchAsync();
            Settle(() => searching.IsCompleted);
            if (!searching.IsCompleted) throw new TimeoutException("Search did not finish.");
            searching.GetAwaiter().GetResult();
            break;
        case "compose":
            viewModel.NewMessageCommand.Execute(null);
            break;
        case "reply":
            viewModel.ReplyAllCommand.Execute(null);
            Settle(() => viewModel.Composers.Count > 0);
            break;
        case "overflow":
            window.Width = 900;
            Settle(() => window.Bounds.Width == 900);
            foreach (var subject in new[] { "Print delivery", "Island tickets", "Friday meeting", "Photo proofs", "Gallery opening" })
            {
                viewModel.NewMessageCommand.Execute(null);
                viewModel.Composers[0].Subject = subject;
            }
            break;
        case "drafts":
            // A reply, then a new message next to it, then a third that pushes the reply into a bar
            viewModel.ReplyCommand.Execute(null);
            Settle(() => viewModel.Composers.Count > 0);
            viewModel.NewMessageCommand.Execute(null);
            viewModel.Composers[0].Subject = "Lunch on Friday?";
            viewModel.NewMessageCommand.Execute(null);
            break;
        case "discard":
            viewModel.NewMessageCommand.Execute(null);
            viewModel.Composers[0].BodyHtml = "<div>Half-written text</div>";
            viewModel.Composers[0].CloseCommand.Execute(null);
            break;
        case "draftsfolder":
            // The first Drafts folder with something in it, its first draft opened for editing
            foreach (var drafts in viewModel.Folders.Where(folder => folder.Role == Badlook.Core.Mail.MailFolderRole.Drafts && folder.Kind == SidebarItemKind.Folder))
            {
                viewModel.SelectedFolder = drafts;
                Settle(() => viewModel.SelectedMessage is { IsDraft: true }, 1500);
                if (viewModel.SelectedMessage is { IsDraft: true })
                    break;
            }

            if (viewModel.SelectedMessage is { IsDraft: true })
            {
                viewModel.EditDraftCommand.Execute(null);
                Settle(() => viewModel.Composers.Count > 0);
            }
            break;
        case "draftattachments":
        {
            var folder = viewModel.Folders.First(f => f.Role == Badlook.Core.Mail.MailFolderRole.Drafts);
            var id = Guid.NewGuid();
            var drafts = new LocalMailDatabase(databasePath).Drafts;
            Task.Run(async () =>
            {
                await drafts.SaveContentAsync(new Badlook.Core.Mail.DraftContent(id, folder.AccountId,
                    "mira@example.org", "", "", "Proofs for Friday", "Hi Mira, here are the proofs and my notes.", null, [], null,
                    [new(Guid.NewGuid(), "Proofs.pdf", "application/pdf", new byte[128_000]),
                     new(Guid.NewGuid(), "Notes.txt", "text/plain", new byte[900])]));
                await drafts.SetOpenAsync(id, false);
            }).GetAwaiter().GetResult();
            viewModel.SelectedFolder = folder;
            Settle(() => viewModel.Messages.Any(m => m.Id == id));
            viewModel.SelectedMessage = viewModel.Messages.Single(m => m.Id == id);
            Settle(() => viewModel.SelectedAttachments.Count == 2);
            break;
        }
        case "attachments":
            // The reader shows the sample attachments; a composer shows attaching files
            Settle(() => viewModel.HasSelectedAttachments, 2000);
            viewModel.NewMessageCommand.Execute(null);
            viewModel.Composers[0].Subject = "Files for Friday";
            viewModel.Composers[0].AddAttachments(
            [
                new Badlook.Core.Mail.AttachmentData(Guid.NewGuid(), "Budget 2026.xlsx", "", new byte[48_000]),
                new Badlook.Core.Mail.AttachmentData(Guid.NewGuid(), "site-photos.zip", "", new byte[26 * 1024 * 1024]),
            ]);
            break;
        case "expanded":
            viewModel.NewMessageCommand.Execute(null);
            viewModel.Composers[0].ToggleExpandedCommand.Execute(null);
            break;
        case "removeaccount":
            viewModel.NewMessageCommand.Execute(null);
            viewModel.Composers[0].Subject = "Local draft";
            goto case "settings";
        case "settings":
            var opening = window.OpenSettingsAsync();
            Settle(() => opening.IsCompleted);
            if (!opening.IsCompleted) throw new TimeoutException("Settings did not load.");
            opening.GetAwaiter().GetResult();
            if (state == "removeaccount")
            {
                var page = (SettingsView)window.FindControl<ContentControl>("SettingsHost")!.Content!;
                var rows = ((SettingsViewModel)page.DataContext!).AccountRows;
                var row = rows.Single(r => r.Account.Id == viewModel.Composers[0].FromAccount!.Id);
                row.RemoveCommand.Execute(null);
                Settle(() => row.IsConfirmingRemove && !row.IsRemoving);
            }
            break;
        case "account":
        {
            // A new account on a custom domain, with the server settings open
            var editor = viewModel.CreateAccountEditor(null);
            editor.DisplayName = "Alex Example";
            editor.EmailAddress = "alex@example.org";
            editor.Password = "not-a-real-password";
            editor.ShowServerSettings = true;
            RenderDialog(new AccountWindow { DataContext = editor }, state, outDir);
            window.Close();
            return;
        }
        case "accountfolders":
        case "accountmailbox":
        {
            // Editing the first account, with the server settings and folders open
            var settings = viewModel.CreateSettingsViewModel();
            _ = settings.ReloadAccountsAsync();
            Settle(() => settings.AccountRows.Count > 0);
            var editor = viewModel.CreateAccountEditor(settings.AccountRows[0].Account);
            editor.ShowServerSettings = true;
            // Another incoming server: the dialog says what saving does to the downloaded mail
            if (state == "accountmailbox")
                editor.ImapHost = "imap.other.example";
            RenderDialog(new AccountWindow { DataContext = editor }, state, outDir);
            window.Close();
            return;
        }
        case "welcome":
            break;
        case "notices":
        case "unsubscribe":
        {
            // The newest message with remote images, given a sample one-click list in this window only.
            // Images are never shown here: that would contact the senders' servers.
            var newsletter = viewModel.Messages.FirstOrDefault(message => message.HasRemoteImages)
                ?? (demo && state == "unsubscribe" ? viewModel.Messages.FirstOrDefault() : null);
            if (newsletter == null)
            {
                Console.Error.WriteLine("No message with remote images to show the notices on");
                break;
            }

            var sample = newsletter with
            {
                MailingList = Badlook.Core.Mail.MailingList.Parse("<https://lists.example.com/u/1>", "List-Unsubscribe=One-Click"),
            };
            viewModel.Messages[viewModel.Messages.IndexOf(newsletter)] = sample;
            viewModel.SelectedMessage = sample;
            if (state == "unsubscribe")
                viewModel.UnsubscribeCommand.Execute(null);
            break;
        }
        case "actions":
            // An account's inbox, so the toolbar shows archive/delete/move for its folders
            viewModel.SelectedFolder = viewModel.Folders.First(folder => folder.Kind == SidebarItemKind.Folder);
            Settle(() => viewModel.CanMoveSelected && viewModel.MoveTargets.Count > 0, 2000);
            break;
        default:
            Console.Error.WriteLine($"Unknown state '{state}', skipping");
            window.Close();
            return;
    }

    Settle(() => false, 500);

    var path = Path.Combine(outDir, $"{state}.png");
    window.CaptureRenderedFrame()!.Save(path, PngBitmapEncoderOptions.Default);
    Console.WriteLine(path);
    window.Close();
}

static void RenderDialog(Window dialog, string state, string outDir)
{
    dialog.Show();
    Settle(() => false, 500);

    var path = Path.Combine(outDir, $"{state}.png");
    dialog.CaptureRenderedFrame()!.Save(path, PngBitmapEncoderOptions.Default);
    Console.WriteLine(path);
    dialog.Close();
}

static void Settle(Func<bool> done, int maxMilliseconds = 5000)
{
    var start = Environment.TickCount64;
    while (!done() && Environment.TickCount64 - start < maxMilliseconds)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(30);
    }

    Dispatcher.UIThread.RunJobs();
}

// Gives the newest inbox message a few attachments, so the reader has something to show
static void AddSampleAttachments(string databasePath)
{
    using var connection = new SqliteConnection($"Data Source={databasePath}");
    connection.Open();
    using var select = connection.CreateCommand();
    select.CommandText = """
        SELECT messages.id FROM messages
        INNER JOIN folders ON folders.id = messages.folder_id
        WHERE folders.role = 1
        ORDER BY messages.date DESC LIMIT 1;
        """;
    if (select.ExecuteScalar() is not string messageId)
        return;

    using var update = connection.CreateCommand();
    update.CommandText = "UPDATE messages SET has_attachments = 1 WHERE id = $id;";
    update.Parameters.AddWithValue("$id", messageId);
    update.ExecuteNonQuery();

    var samples = new[]
    {
        ("Quarterly report.pdf", "application/pdf", 182_000),
        ("IMG_2041.jpg", "image/jpeg", 2_400_000),
        ("setup.exe", "application/octet-stream", 900_000),
    };
    for (var i = 0; i < samples.Length; i++)
    {
        var (name, type, size) = samples[i];
        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO attachments (id, message_id, position, file_name, content_type, size, content)
            VALUES ($id, $message_id, $position, $name, $type, $size, $content);
            """;
        insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        insert.Parameters.AddWithValue("$message_id", messageId);
        insert.Parameters.AddWithValue("$position", i);
        insert.Parameters.AddWithValue("$name", name);
        insert.Parameters.AddWithValue("$type", type);
        insert.Parameters.AddWithValue("$size", size);
        insert.Parameters.AddWithValue("$content", new byte[16]);
        insert.ExecuteNonQuery();
    }
}

static void MarkRecentMessagesUnread(string databasePath)
{
    using var connection = new SqliteConnection($"Data Source={databasePath}");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "UPDATE messages SET is_read = 0 WHERE id IN (SELECT id FROM messages ORDER BY date DESC LIMIT 4 OFFSET 1);";
    command.ExecuteNonQuery();
}

// Hands out the user's settings without ever writing them back
sealed class ReadOnlySettingsStore(AppSettings settings) : IAppSettingsStore
{
    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(settings);

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

// No passwords, and nothing is ever written to the system keyring
sealed class NoCredentialStore : Badlook.Core.Accounts.ICredentialStore
{
    public Task<Badlook.Core.Accounts.AccountCredentials?> GetAsync(Badlook.Core.Accounts.MailAccount account, CancellationToken cancellationToken = default) =>
        Task.FromResult<Badlook.Core.Accounts.AccountCredentials?>(null);

    public Task SaveAsync(Badlook.Core.Accounts.MailAccount account, Badlook.Core.Accounts.AccountCredentials credentials, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task DeleteAsync(Badlook.Core.Accounts.MailAccount account, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

public sealed class ScreenshotApp : App
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<ScreenshotApp>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .WithInterFont();
}

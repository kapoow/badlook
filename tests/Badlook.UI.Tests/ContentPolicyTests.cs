using Badlook.Core.Mail;
using Badlook.Storage.Database;
using Badlook.Sync;
using Microsoft.Data.Sqlite;
using Badlook.UI.Services;
using Badlook.UI.Views.Editor;
using Badlook.UI.ViewModels;
using Badlook.UI.Views;

namespace Badlook.UI.Tests;

public sealed class ContentPolicyTests
{
    [Theory]
    [InlineData("report.PDF", "application/pdf", true)]
    [InlineData("notes.txt", "text/plain", true)]
    [InlineData("photo.jpg", "application/octet-stream", false)]
    [InlineData("report.pdf.exe", "application/pdf", false)]
    [InlineData("report.docx", "application/msword", false)]
    [InlineData("report.svg", "image/svg+xml", false)]
    [InlineData("report.html", "text/html", false)]
    [InlineData("report.pdf.", "application/pdf", false)]
    [InlineData("../report.pdf", "application/pdf", false)]
    [InlineData("CON.txt", "text/plain", false)]
    [InlineData("file\u202e.txt", "text/plain", false)]
    public void DirectOpeningRequiresSafeNameAndMatchingType(string name, string mime, bool expected) =>
        Assert.Equal(expected, AttachmentFiles.CanOpen(name, mime));

    [Theory]
    [InlineData("report.exe", "application/pdf")]
    [InlineData("report.pdf", "application/pdf")]
    [InlineData("photo.png", "image/png")]
    public async Task RejectedAttachmentNeverInvokesSystemLauncher(string fileName, string mime)
    {
        var owner = new MainWindowViewModel();
        var file = new AttachmentItemViewModel(Guid.NewGuid(), fileName, mime, 4, "text"u8.ToArray());
        var launches = 0;
        await owner.OpenAttachmentAsync(file, _ => launches++);
        Assert.Equal(0, launches);
        Assert.Contains("Save As", owner.StatusText);
    }

    [Fact]
    public void EditorAcceptsOnlyTheBundledPage()
    {
        Assert.True(HtmlEditor.IsEditorPage(HtmlEditor.EditorPage));
        Assert.False(HtmlEditor.IsEditorPage(null));
        Assert.False(HtmlEditor.IsEditorPage(new Uri(HtmlEditor.EditorPage, "other.html")));
        Assert.False(HtmlEditor.IsEditorPage(new Uri(HtmlEditor.EditorPage, "?other")));
        Assert.False(HtmlEditor.IsEditorPage(new Uri("https://example.com/editor.html")));
    }

    [Fact]
    public async Task AttachmentReadEnforcesRemainingBudgetEvenWithUnknownSize()
    {
        using var exact = new MemoryStream(new byte[8]);
        Assert.Equal(8, (await AttachmentFiles.ReadForDraftAsync(exact, 8)).Length);
        using var large = new MemoryStream(new byte[9]);
        await Assert.ThrowsAsync<InvalidDataException>(() => AttachmentFiles.ReadForDraftAsync(large, 8));
        Assert.Equal(0, large.Position);
        using var unknown = new NonSeekableStream(new byte[30]);
        await Assert.ThrowsAsync<InvalidDataException>(() => AttachmentFiles.ReadForDraftAsync(unknown, 8));
        Assert.Equal(9, unknown.Position);
    }

    private sealed class NonSeekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task CleanupOnlyRemovesOldCopiesWithOwnedNames()
    {
        var profile = Directory.CreateTempSubdirectory("badlook-test-");
        try
        {
            var database = Path.Combine(profile.FullName, "test.sqlite");
            var old = await OpenedAttachments.WriteAsync(database, ".txt", [1]);
            var current = await OpenedAttachments.WriteAsync(database, ".txt", [2]);
            var other = Path.Combine(OpenedAttachments.DirectoryFor(database), "attachment-other.txt");
            await File.WriteAllTextAsync(other, "keep");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-2));
            if (OperatingSystem.IsWindows())
            {
                await AttachmentFiles.MarkDownloadedAsync(current);
                Assert.Contains("ZoneId=3", await File.ReadAllTextAsync(current + ":Zone.Identifier"));
            }
            else
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(current));
            OpenedAttachments.Clean(database);
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(current));
            Assert.True(File.Exists(other));
        }
        finally
        {
            profile.Delete(true);
        }
    }

    [Fact]
    public async Task FailedCloseKeepsSavedDraftVisible()
    {
        var path = Path.Combine(Path.GetTempPath(), $"badlook-close-{Guid.NewGuid():N}.sqlite");
        var db = new LocalMailDatabase(path);
        await db.InitializeAsync();
        // Purely local save and close. No server or credential store is involved.
        var service = new MailDraftService(db.Accounts, db.Folders, db.Messages, db.Drafts, null!, null!);
        var owner = new MainWindowViewModel();
        owner.ApplyLoadedData(MainWindowData.CreateDesignData() with { DraftService = service, Messages = [] });
        var draft = new ComposerViewModel(owner, Guid.NewGuid(), false, "New", ComposeDraft.Empty,
            "", [], [], null, null);
        owner.Composers.Add(draft);
        draft.Subject = "Still open";

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER fail_close BEFORE UPDATE OF is_open ON drafts WHEN NEW.is_open = 0
            BEGIN SELECT RAISE(ABORT, 'Simulated close error'); END;
            """;
        await command.ExecuteNonQueryAsync();

        await owner.CloseDraftAsync(draft);

        Assert.Same(draft, Assert.Single(owner.Composers));
        Assert.Contains("could not be closed", draft.Error);
        var saved = Assert.Single(await db.Drafts.ListOpenAsync());
        Assert.Equal("Still open", saved.Subject);
        Assert.Equal(draft.DraftId, saved.Id);
    }

    [Fact]
    public async Task UnsavedDraftStaysOpenIfStorageIsUnavailable()
    {
        var owner = new MainWindowViewModel();
        var draft = new ComposerViewModel(owner, Guid.NewGuid(), false, "New", ComposeDraft.Empty,
            "", [], [], null, null);
        owner.Composers.Add(draft);
        draft.Subject = "Keep this";
        await owner.CloseDraftAsync(draft);
        Assert.Same(draft, Assert.Single(owner.Composers));
        Assert.False(await owner.ShutdownAsync());
        Assert.True(draft.HasUnsavedChanges);
        await owner.DiscardDraftAsync(draft);
        Assert.True(await owner.ShutdownAsync());
    }

    [Fact]
    public void OpeningAlsoChecksFileContents()
    {
        Assert.True(AttachmentFiles.MatchesContent("report.pdf", "%PDF-1.7"u8));
        Assert.False(AttachmentFiles.MatchesContent("report.pdf", "Hello"u8));
        Assert.False(AttachmentFiles.MatchesContent("report.txt", new byte[8]));
    }

    [Fact]
    public void ImagesMustFitBothIndividualAndRemainingBudget()
    {
        Assert.True(MailHtmlView.FitsImageBudget(400, 300, 120000));
        Assert.False(MailHtmlView.FitsImageBudget(400, 300, 119999));
        Assert.False(MailHtmlView.FitsImageBudget(4000, 4000, 16000000));
        Assert.False(MailHtmlView.FitsImageBudget(int.MaxValue, int.MaxValue, long.MaxValue));
    }
}

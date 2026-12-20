// Run through check-keyring.sh, which provides a private session bus and temporary HOME.
#:project ../../src/Badlook.Credentials/Badlook.Credentials.csproj
#:project ../../src/Badlook.Storage/Badlook.Storage.csproj
#:project ../../src/Badlook.Sync/Badlook.Sync.csproj
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true

using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Credentials;
using Badlook.Storage.Database;
using Badlook.Sync;

if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("BADLOOK_TEST_KEYRING") != Environment.CurrentDirectory ||
    string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
    throw new InvalidOperationException("Run check-keyring.sh instead.");

var db = new LocalMailDatabase(Path.GetFullPath("test.sqlite"));
await db.InitializeAsync();
var account = new MailAccount(Guid.NewGuid(), "Test", new EmailAddress("ring@example.invalid"),
    "imap.invalid", 993, true, "smtp.invalid", 465, true);
var credentials = new AccountCredentials("test", "synthetic-Åäö");
var replacement = new AccountCredentials("other", "synthetic-other");
var store = SystemCredentialStore.ForCurrentPlatform("first");
var other = SystemCredentialStore.ForCurrentPlatform("second");
// No network operations in this test.
var setup = new AccountSetupService(db.Accounts, store, null!, null!);

switch (args.Single())
{
    case "missing":
        await ExpectUnavailable(() => store.GetAsync(account));
        await ExpectUnavailable(() => store.SaveAsync(account, credentials));
        await ExpectUnavailable(() => store.DeleteAsync(account));
        break;
    case "save":
        Check(await store.GetAsync(account) == null);
        await setup.SaveAsync(account, credentials);
        Check(await other.GetAsync(account) == null);
        await other.SaveAsync(account, replacement);
        Check(await SystemCredentialStore.ForCurrentPlatform("first").GetAsync(account) == credentials);
        // Simulate exit after committing new settings but before clearing the old login.
        await db.Accounts.UpsertAsync(account with { SmtpHost = "changed.invalid" });
        Check(await setup.HasPendingCleanupAsync());
        break;
    case "locked":
        await ExpectUnavailable(() => store.GetAsync(account));
        await ExpectUnavailable(() => store.SaveAsync(account, replacement));
        await ExpectUnavailable(() => store.DeleteAsync(account));
        await setup.RetryCleanupAsync();
        Check(await setup.HasPendingCleanupAsync());
        break;
    case "retry":
        Check(await store.GetAsync(account) == credentials);
        await setup.RetryCleanupAsync();
        Check(!await setup.HasPendingCleanupAsync());
        Check(await SystemCredentialStore.ForCurrentPlatform("first").GetAsync(account) == null);
        await store.DeleteAsync(account);
        Check(await other.GetAsync(account) == replacement);
        await other.DeleteAsync(account);
        break;
    default:
        throw new ArgumentException();
}
Console.WriteLine($"Keyring check passed ({args[0]}).");

static async Task ExpectUnavailable(Func<Task> operation)
{
    try { await operation(); }
    catch (CredentialStoreUnavailableException) { return; }
    throw new InvalidOperationException("Expected an unavailable keyring.");
}

static void Check(bool success)
{
    if (!success) throw new InvalidOperationException("Unexpected keyring or cleanup state.");
}

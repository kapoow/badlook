// Adds the test server's accounts to a Badlook data directory, the way the account dialog does
// (connection test first, password to the system credential store, account row to SQLite).
//   dotnet run tools/testmail/AddTestAccounts.cs [data dir]     (default: tools/testmail/docker-data/badlook)
// Refuses the real data directory: this is only for test profiles.
#:project ../../src/Badlook.Sync/Badlook.Sync.csproj
#:project ../../src/Badlook.Storage/Badlook.Storage.csproj
#:project ../../src/Badlook.Mail/Badlook.Mail.csproj
#:project ../../src/Badlook.Credentials/Badlook.Credentials.csproj
// File-based apps default to AOT, which turns off the reflection JSON the credential store uses
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true

using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Credentials;
using Badlook.Mail;
using Badlook.Mail.Imap;
using Badlook.Mail.Smtp;
using Badlook.Storage.Database;
using Badlook.Sync;

var testmailDirectory = Path.GetDirectoryName(Path.GetFullPath(AppContext.GetData("EntryPointFilePath") as string ?? "tools/testmail/AddTestAccounts.cs"))!;
var dataDirectory = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(testmailDirectory, "docker-data", "badlook"));
var databasePath = Path.Combine(dataDirectory, "badlook.sqlite");
if (Path.GetFullPath(databasePath) == Path.GetFullPath(LocalMailDatabase.GetDefaultDatabasePath()))
{
    Console.Error.WriteLine("That is the real Badlook database; use a separate data directory.");
    return 1;
}

Directory.CreateDirectory(dataDirectory);
var database = new LocalMailDatabase(databasePath);
await database.InitializeAsync();

var policy = ServerCertificatePolicy.AlsoTrusting(Path.Combine(testmailDirectory, "docker-data", "ssl", "cert.pem"));
var store = SystemCredentialStore.ForCurrentPlatform(dataDirectory);
var setup = new AccountSetupService(
    database.Accounts, store, new ImapMailServerConnector(policy), new SmtpMailSender(policy));
var existing = await setup.ListAsync();

foreach (var (name, address) in new[] { ("Alice Test", "alice@badlook.test"), ("Bob Test", "bob@badlook.test") })
{
    var previous = existing.FirstOrDefault(account => account.EmailAddress.Address == address);
    if (previous != null && await setup.GetCredentialsAsync(previous) != null)
    {
        Console.WriteLine($"{address}: already added");
        continue;
    }

    var account = new MailAccount(previous?.Id ?? Guid.NewGuid(), name, new EmailAddress(address, name), "localhost", 3993, true, "localhost", 3465, true);
    if (previous != null && !previous.HasSameServers(account))
        throw new InvalidOperationException($"Unexpected test server for {address}.");
    var credentials = new AccountCredentials(address, "badlook-test");
    var test = await setup.TestAsync(account, credentials);
    if (!test.Succeeded)
    {
        Console.Error.WriteLine($"{address}: connection test failed (IMAP: {test.ImapError ?? "ok"}, SMTP: {test.SmtpError ?? "ok"}). Is tools/testmail/reset.sh running?");
        return 1;
    }

    if (previous == null)
        await setup.SaveAsync(account, credentials);
    else
        await store.SaveAsync(previous, credentials);
    Console.WriteLine($"{address}: added");
}

Console.WriteLine($"Test profile: {dataDirectory}");
return 0;

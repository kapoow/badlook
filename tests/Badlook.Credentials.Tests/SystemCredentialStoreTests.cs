using Badlook.Core.Accounts;
using Badlook.Core.Mail;

namespace Badlook.Credentials.Tests;

public sealed class SystemCredentialStoreTests
{
    private static readonly MailAccount Account =
        new(Guid.NewGuid(), "Me", new EmailAddress("Me@Example.com"), "imap", 993, true, "smtp", 465, true);

    [Fact]
    public async Task ProfileKeysNeverReadOrRemoveNormalOrOtherProfileCredentials()
    {
        var backend = new MemoryBackend();
        backend.Secrets["me@example.com"] = new("me", "legacy");
        await new SystemCredentialStore(backend).SaveAsync(Account, new("me", "normal"));
        var first = new SystemCredentialStore(backend, "first");
        Assert.Null(await first.GetAsync(Account));
        await first.SaveAsync(Account, new("me", "test"));
        var second = new SystemCredentialStore(backend, "second");
        Assert.Null(await second.GetAsync(Account));
        await second.SaveAsync(Account, new("me", "second"));
        var reopened = new SystemCredentialStore(backend, Path.GetFullPath("first/./"));
        Assert.Equal("test", (await reopened.GetAsync(Account))!.Password);
        await reopened.DeleteAsync(Account);
        Assert.Equal("legacy", backend.Secrets["me@example.com"].Password);
        Assert.Equal("normal", (await new SystemCredentialStore(backend).GetAsync(Account))!.Password);
        Assert.Equal("second", (await new SystemCredentialStore(backend, "second").GetAsync(Account))!.Password);
    }

    [Fact]
    public async Task ReadsTheSystemStoreOnceAndFallsBackToTheBareAddressEntry()
    {
        var backend = new MemoryBackend();
        backend.Secrets["me@example.com"] = new AccountCredentials("me", "secret");
        var store = new SystemCredentialStore(backend);

        Assert.Equal("secret", (await store.GetAsync(Account))!.Password);
        Assert.Equal("secret", (await store.GetAsync(Account with { Id = Guid.NewGuid() }))!.Password);

        Assert.Equal(2, backend.Reads); // the address-and-servers entry, then the older bare-address one
    }

    [Fact]
    public async Task NewServerSettingsGetTheirOwnEntry()
    {
        var backend = new MemoryBackend();
        backend.Secrets["me@example.com"] = new AccountCredentials("me", "from before");
        var store = new SystemCredentialStore(backend);
        var moved = Account with { ImapHost = "imap.other.example" };

        // Saved for new settings that the database doesn't use yet (or never will, after a crash)
        await store.SaveAsync(moved, new AccountCredentials("me", "for the new server"));
        Assert.Equal("from before", (await new SystemCredentialStore(backend).GetAsync(Account))!.Password);
        Assert.Equal("for the new server", (await new SystemCredentialStore(backend).GetAsync(moved))!.Password);

        // The old settings' entry goes once they are no longer used, the bare-address one with it
        await store.DeleteAsync(Account);
        Assert.Null(await store.GetAsync(Account));
        Assert.Null(await new SystemCredentialStore(backend).GetAsync(Account));
        Assert.Equal("for the new server", (await store.GetAsync(moved))!.Password);
        Assert.Equal([SystemCredentialStore.Key(moved)], backend.Secrets.Keys);
    }

    [Fact]
    public async Task SaveAndDelete_UpdateTheCache()
    {
        var backend = new MemoryBackend();
        var store = new SystemCredentialStore(backend);

        Assert.Null(await store.GetAsync(Account));
        await store.SaveAsync(Account, new AccountCredentials("me", "new"));
        Assert.Equal("new", (await store.GetAsync(Account))!.Password);
        Assert.Equal("Badlook: Me <Me@Example.com>", backend.Labels[SystemCredentialStore.Key(Account)]);
        Assert.StartsWith("me@example.com#", SystemCredentialStore.Key(Account));

        await store.DeleteAsync(Account);
        Assert.Null(await store.GetAsync(Account));
        Assert.Empty(backend.Secrets);
        Assert.Equal(2, backend.Reads);
    }

    [Fact]
    public async Task UnavailableStore_IsNotRememberedSoItCanBeRetried()
    {
        var backend = new MemoryBackend { Unavailable = true };
        var store = new SystemCredentialStore(backend);

        await Assert.ThrowsAsync<CredentialStoreUnavailableException>(() => store.GetAsync(Account));

        backend.Unavailable = false;
        backend.Secrets["me@example.com"] = new AccountCredentials("me", "unlocked");
        Assert.Equal("unlocked", (await store.GetAsync(Account))!.Password);
    }

    private sealed class MemoryBackend : ISecretBackend
    {
        public Dictionary<string, AccountCredentials> Secrets { get; } = [];
        public Dictionary<string, string> Labels { get; } = [];
        public int Reads { get; private set; }
        public bool Unavailable { get; set; }

        public AccountCredentials? Read(string key)
        {
            ThrowIfUnavailable();
            Reads++;
            return Secrets.GetValueOrDefault(key);
        }

        public void Write(string key, string label, AccountCredentials credentials)
        {
            ThrowIfUnavailable();
            Secrets[key] = credentials;
            Labels[key] = label;
        }

        public void Delete(string key)
        {
            ThrowIfUnavailable();
            Secrets.Remove(key);
        }

        private void ThrowIfUnavailable()
        {
            if (Unavailable)
                throw new CredentialStoreUnavailableException("Keyring locked");
        }
    }
}

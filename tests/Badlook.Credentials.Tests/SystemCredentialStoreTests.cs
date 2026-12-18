using Badlook.Core.Accounts;
using Badlook.Core.Mail;

namespace Badlook.Credentials.Tests;

public sealed class SystemCredentialStoreTests
{
    private static readonly MailAccount Account =
        new(Guid.NewGuid(), "Me", new EmailAddress("Me@Example.com"), "imap", 993, true, "smtp", 465, true);

    [Fact]
    public async Task ReadsTheSystemStoreOnceAndKeysByAddress()
    {
        var backend = new MemoryBackend();
        backend.Secrets["me@example.com"] = new AccountCredentials("me", "secret");
        var store = new SystemCredentialStore(backend);

        Assert.Equal("secret", (await store.GetAsync(Account))!.Password);
        Assert.Equal("secret", (await store.GetAsync(Account with { Id = Guid.NewGuid() }))!.Password);

        Assert.Equal(1, backend.Reads);
    }

    [Fact]
    public async Task SaveAndDelete_UpdateTheCache()
    {
        var backend = new MemoryBackend();
        var store = new SystemCredentialStore(backend);

        Assert.Null(await store.GetAsync(Account));
        await store.SaveAsync(Account, new AccountCredentials("me", "new"));
        Assert.Equal("new", (await store.GetAsync(Account))!.Password);
        Assert.Equal("Badlook: Me <Me@Example.com>", backend.Labels["me@example.com"]);

        await store.DeleteAsync(Account);
        Assert.Null(await store.GetAsync(Account));
        Assert.Empty(backend.Secrets);
        Assert.Equal(1, backend.Reads);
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

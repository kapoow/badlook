using Badlook.Core.Accounts;

namespace Badlook.Credentials;

/// <summary>
/// Account passwords in the operating system's credential store: Windows Credential Manager,
/// or the Secret Service keyring on Linux. Passwords are read once and kept in memory while the
/// app runs, so a keyring unlock prompt shows at most once.
/// </summary>
public sealed class SystemCredentialStore : ICredentialStore
{
    private readonly ISecretBackend _backend;
    private readonly Dictionary<string, AccountCredentials?> _cache = [];

    // One request at a time, so parallel syncs don't each raise an unlock prompt
    private readonly SemaphoreSlim _lock = new(1, 1);

    internal SystemCredentialStore(ISecretBackend backend)
    {
        _backend = backend;
    }

    public static SystemCredentialStore ForCurrentPlatform()
    {
        ISecretBackend backend = OperatingSystem.IsWindows()
            ? new WindowsCredentialBackend()
            : OperatingSystem.IsLinux()
                ? new LibSecretBackend()
                : new UnsupportedBackend();
        return new SystemCredentialStore(backend);
    }

    public Task<AccountCredentials?> GetAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        var key = Key(account);
        return WithLockAsync(() =>
        {
            if (_cache.TryGetValue(key, out var cached))
                return cached;

            var credentials = _backend.Read(key);
            _cache[key] = credentials;
            return credentials;
        }, cancellationToken);
    }

    public Task SaveAsync(MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken = default)
    {
        var key = Key(account);
        return WithLockAsync(() =>
        {
            _backend.Write(key, $"Badlook: {account.DisplayName} <{account.EmailAddress.Address}>", credentials);
            _cache[key] = credentials;
            return credentials;
        }, cancellationToken);
    }

    public Task DeleteAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        var key = Key(account);
        return WithLockAsync(() =>
        {
            _backend.Delete(key);
            _cache[key] = null;
            return null;
        }, cancellationToken);
    }

    private static string Key(MailAccount account) => account.EmailAddress.NormalizedAddress;

    private async Task<AccountCredentials?> WithLockAsync(Func<AccountCredentials?> action, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The backend blocks (and may wait for an unlock prompt), so keep it off the caller's thread
            return await Task.Run(action, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private sealed class UnsupportedBackend : ISecretBackend
    {
        public AccountCredentials? Read(string key) => throw Unsupported();

        public void Write(string key, string label, AccountCredentials credentials) => throw Unsupported();

        public void Delete(string key) => throw Unsupported();

        private static CredentialStoreUnavailableException Unsupported() =>
            new("Saving passwords is not supported on this operating system yet.");
    }
}

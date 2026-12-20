using System.Security.Cryptography;
using System.Text;
using Badlook.Core.Accounts;

namespace Badlook.Credentials;

/// <summary>
/// Account passwords in the operating system's credential store: Windows Credential Manager,
/// or the Secret Service keyring on Linux. Passwords are read once and kept in memory while the
/// app runs, so a keyring unlock prompt shows at most once.
/// A login is stored for an address and its servers together, so new settings get a new entry and
/// a password can't be paired with servers it wasn't saved for. Entries from before that, under
/// the bare address, are still read until the account's settings change.
/// </summary>
public sealed class SystemCredentialStore : ICredentialStore
{
    private readonly ISecretBackend _backend;
    private readonly Dictionary<string, AccountCredentials?> _cache = [];

    // One request at a time, so parallel syncs don't each raise an unlock prompt
    private readonly SemaphoreSlim _lock = new(1, 1);

    private readonly string _prefix = "";

    internal SystemCredentialStore(ISecretBackend backend, string? dataDirectory = null)
    {
        _backend = backend;
        if (dataDirectory != null)
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
            if (OperatingSystem.IsWindows())
                path = path.ToUpperInvariant();
            _prefix = $"profile/{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)))}/";
        }
    }

    public static SystemCredentialStore ForCurrentPlatform(string? dataDirectory = null)
    {
        ISecretBackend backend = OperatingSystem.IsWindows()
            ? new WindowsCredentialBackend()
            : OperatingSystem.IsLinux()
                ? new LibSecretBackend()
                : new UnsupportedBackend();
        return new SystemCredentialStore(backend, dataDirectory);
    }

    public Task<AccountCredentials?> GetAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        var key = ScopedKey(account);
        return WithLockAsync(() =>
        {
            if (_cache.TryGetValue(key, out var cached))
                return cached;

            var credentials = _backend.Read(key) ?? (_prefix.Length == 0 ? _backend.Read(LegacyKey(account)) : null);
            _cache[key] = credentials;
            return credentials;
        }, cancellationToken);
    }

    public Task SaveAsync(MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken = default)
    {
        var key = ScopedKey(account);
        return WithLockAsync(() =>
        {
            _backend.Write(key, $"Badlook: {account.DisplayName} <{account.EmailAddress.Address}>", credentials);
            _cache[key] = credentials;
            return credentials;
        }, cancellationToken);
    }

    public Task DeleteAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        var key = ScopedKey(account);
        return WithLockAsync(() =>
        {
            _backend.Delete(key);
            if (_prefix.Length == 0)
            {
                _backend.Delete(LegacyKey(account));
                // Other settings of the address may have been read from the removed bare-address entry
                foreach (var cached in _cache.Keys.Where(cached => cached.StartsWith(LegacyKey(account) + "#", StringComparison.Ordinal)).ToList())
                    _cache.Remove(cached);
            }
            _cache[key] = null;
            return null;
        }, cancellationToken);
    }

    // Profile identifiers contain no @, so they cannot collide with an address in the default store.
    private string ScopedKey(MailAccount account)
    {
        var key = Key(account);
        return _prefix.Length == 0 ? key : _prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    internal static string Key(MailAccount account)
    {
        var servers = string.Join('|',
            account.ImapHost.Trim().ToLowerInvariant(), account.ImapPort, account.ImapUseSsl,
            account.SmtpHost.Trim().ToLowerInvariant(), account.SmtpPort, account.SmtpUseSsl);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(servers)));
        return $"{LegacyKey(account)}#{hash[..16]}";
    }

    private static string LegacyKey(MailAccount account) => account.EmailAddress.NormalizedAddress;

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

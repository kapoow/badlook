using Badlook.Core.Accounts;

namespace Badlook.Credentials;

/// <summary>
/// One operating system credential store. Calls block (the store may show an unlock prompt),
/// so callers run them off the UI thread.
/// </summary>
internal interface ISecretBackend
{
    AccountCredentials? Read(string key);

    void Write(string key, string label, AccountCredentials credentials);

    void Delete(string key);
}

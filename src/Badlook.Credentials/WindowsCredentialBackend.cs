using System.ComponentModel;
using System.Runtime.InteropServices;
using Badlook.Core.Accounts;

namespace Badlook.Credentials;

/// <summary>
/// Windows Credential Manager (generic credentials, encrypted per Windows user).
/// Shown under "Windows Credentials" as "Badlook:address".
/// </summary>
internal sealed class WindowsCredentialBackend : ISecretBackend
{
    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public AccountCredentials? Read(string key)
    {
        if (!CredRead(Target(key), CredTypeGeneric, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorNotFound ? null : throw Unavailable(error);
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            var password = credential.CredentialBlobSize == 0
                ? string.Empty
                : Marshal.PtrToStringUni(credential.CredentialBlob, credential.CredentialBlobSize / 2);
            return new AccountCredentials(Marshal.PtrToStringUni(credential.UserName) ?? string.Empty, password);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public void Write(string key, string label, AccountCredentials credentials)
    {
        var target = Marshal.StringToCoTaskMemUni(Target(key));
        var comment = Marshal.StringToCoTaskMemUni(label);
        var userName = Marshal.StringToCoTaskMemUni(credentials.Username);
        var blob = Marshal.StringToCoTaskMemUni(credentials.Password);
        try
        {
            var credential = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                Comment = comment,
                CredentialBlobSize = credentials.Password.Length * 2,
                CredentialBlob = blob,
                Persist = CredPersistLocalMachine,
                UserName = userName,
            };

            if (!CredWrite(ref credential, 0))
                throw Unavailable(Marshal.GetLastWin32Error());
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUnicode(blob);
            Marshal.FreeCoTaskMem(target);
            Marshal.FreeCoTaskMem(comment);
            Marshal.FreeCoTaskMem(userName);
        }
    }

    public void Delete(string key)
    {
        if (!CredDelete(Target(key), CredTypeGeneric, 0))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorNotFound)
                throw Unavailable(error);
        }
    }

    private static string Target(string key) => $"Badlook:{key}";

    private static CredentialStoreUnavailableException Unavailable(int error)
    {
        return new CredentialStoreUnavailableException(
            $"Windows Credential Manager refused the request: {new Win32Exception(error).Message}");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}

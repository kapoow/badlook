using System.Runtime.InteropServices;
using System.Text.Json;
using Badlook.Core.Accounts;

namespace Badlook.Credentials;

/// <summary>
/// The Linux keyring (freedesktop Secret Service, e.g. gnome-keyring or KWallet) through libsecret.
/// Items are stored in the default ("login") collection with a Badlook schema, so they show up
/// in tools like Seahorse. A locked keyring is unlocked with the desktop's own prompt.
/// </summary>
internal sealed class LibSecretBackend : ISecretBackend
{
    private const string LibSecret = "libsecret-1.so.0";
    private const string LibGlib = "libglib-2.0.so.0";
    private const string LibGobject = "libgobject-2.0.so.0";
    private const int SecretSearchAll = 1 << 1; // SECRET_SEARCH_ALL, without SECRET_SEARCH_UNLOCK
    private const string SchemaName = "se.badlook.MailAccount";
    private const string AppAttribute = "app";
    private const string AccountAttribute = "account";

    private static readonly Lazy<IntPtr> Schema = new(CreateSchema);
    private static readonly Lazy<(IntPtr Hash, IntPtr Equal)> StringFunctions = new(() =>
    {
        var glib = NativeLibrary.Load(LibGlib);
        return (NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
    });
    private static readonly Lazy<IntPtr> ObjectUnref = new(() =>
        NativeLibrary.GetExport(NativeLibrary.Load(LibGobject), "g_object_unref"));

    public AccountCredentials? Read(string key)
    {
        var secret = Call(attributes =>
        {
            var password = secret_password_lookupv_sync(Schema.Value, attributes, IntPtr.Zero, out var error);
            ThrowIfError(error);
            if (password == IntPtr.Zero)
            {
                // A lookup also comes back empty when the item is in a locked keyring and the unlock
                // prompt was dismissed or never shown, so don't report that as a missing password
                if (ItemExists(attributes))
                    throw new CredentialStoreUnavailableException(
                        "The keyring is locked. Unlock it in your system password manager and sync again.");
                return null;
            }

            try
            {
                return Marshal.PtrToStringUTF8(password);
            }
            finally
            {
                // Overwrites the copy libsecret holds before freeing it
                secret_password_free(password);
            }
        }, key);

        return secret == null ? null : JsonSerializer.Deserialize<StoredSecret>(secret)?.ToCredentials();
    }

    public void Write(string key, string label, AccountCredentials credentials)
    {
        var secret = JsonSerializer.Serialize(new StoredSecret(credentials.Username, credentials.Password));
        Call(attributes =>
        {
            var stored = secret_password_storev_sync(Schema.Value, attributes, IntPtr.Zero, label, secret, IntPtr.Zero, out var error);
            ThrowIfError(error);
            if (stored == 0)
                throw new CredentialStoreUnavailableException("Could not save the password. Unlock the keyring and try again.");
            return (string?)null;
        }, key);
    }

    public void Delete(string key)
    {
        Call(attributes =>
        {
            secret_password_clearv_sync(Schema.Value, attributes, IntPtr.Zero, out var error);
            ThrowIfError(error);
            // Clear only removes unlocked matches. A missing item is fine, a locked one must be retried.
            if (ItemExists(attributes))
                throw new CredentialStoreUnavailableException("Could not remove the password. Unlock the keyring and try again.");
            return (string?)null;
        }, key);
    }

    /// <summary>
    /// Runs a libsecret call with the lookup attributes for <paramref name="key"/>,
    /// turning a missing library or keyring service into <see cref="CredentialStoreUnavailableException"/>.
    /// </summary>
    private static string? Call(Func<IntPtr, string?> action, string key)
    {
        var allocated = new List<IntPtr>();
        var attributes = IntPtr.Zero;
        try
        {
            var functions = StringFunctions.Value;
            attributes = g_hash_table_new(functions.Hash, functions.Equal);
            foreach (var (name, value) in new[] { (AppAttribute, "badlook"), (AccountAttribute, key) })
            {
                var namePointer = Marshal.StringToCoTaskMemUTF8(name);
                var valuePointer = Marshal.StringToCoTaskMemUTF8(value);
                allocated.Add(namePointer);
                allocated.Add(valuePointer);
                g_hash_table_insert(attributes, namePointer, valuePointer);
            }

            return action(attributes);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new CredentialStoreUnavailableException(
                "The keyring library (libsecret) is not installed. Install libsecret-1-0 and a keyring such as gnome-keyring.", ex);
        }
        finally
        {
            if (attributes != IntPtr.Zero)
            {
                g_hash_table_unref(attributes);
            }

            allocated.ForEach(Marshal.FreeCoTaskMem);
        }
    }

    /// <summary>
    /// Whether an item matches, locked or not. Searching without SECRET_SEARCH_UNLOCK never prompts
    /// and also returns locked items (without their secrets).
    /// </summary>
    private static bool ItemExists(IntPtr attributes)
    {
        var items = secret_password_searchv_sync(Schema.Value, attributes, SecretSearchAll, IntPtr.Zero, out var error);
        ThrowIfError(error);
        if (items == IntPtr.Zero)
            return false;

        g_list_free_full(items, ObjectUnref.Value);
        return true;
    }

    private static void ThrowIfError(IntPtr error)
    {
        if (error == IntPtr.Zero)
            return;

        // GError: { GQuark domain; gint code; gchar *message; }
        var message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)) ?? "unknown error";
        g_error_free(error);

        throw new CredentialStoreUnavailableException(message.Contains("org.freedesktop.secrets", StringComparison.Ordinal)
            ? "Check that a keyring service such as gnome-keyring is installed and running."
            : "The keyring refused the request. Unlock it and try again.");
    }

    private static IntPtr CreateSchema()
    {
        // Lives for the whole process, like the static schemas libsecret expects
        var schema = new SecretSchema
        {
            Name = Marshal.StringToCoTaskMemUTF8(SchemaName),
            Flags = 0, // SECRET_SCHEMA_NONE
            Attributes = new SecretSchemaAttribute[32],
        };
        schema.Attributes[0] = new SecretSchemaAttribute { Name = Marshal.StringToCoTaskMemUTF8(AppAttribute), Type = 0 };
        schema.Attributes[1] = new SecretSchemaAttribute { Name = Marshal.StringToCoTaskMemUTF8(AccountAttribute), Type = 0 };

        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<SecretSchema>());
        Marshal.StructureToPtr(schema, pointer, false);
        return pointer;
    }

    private sealed record StoredSecret(string Username, string Password)
    {
        public AccountCredentials ToCredentials() => new(Username, Password);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecretSchemaAttribute
    {
        public IntPtr Name;
        public int Type; // SECRET_SCHEMA_ATTRIBUTE_STRING = 0
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecretSchema
    {
        public IntPtr Name;
        public int Flags;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public SecretSchemaAttribute[] Attributes;

        public int Reserved;
        public IntPtr Reserved1;
        public IntPtr Reserved2;
        public IntPtr Reserved3;
        public IntPtr Reserved4;
        public IntPtr Reserved5;
        public IntPtr Reserved6;
        public IntPtr Reserved7;
    }

    [DllImport(LibSecret)]
    private static extern IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [DllImport(LibSecret)]
    private static extern int secret_password_storev_sync(
        IntPtr schema,
        IntPtr attributes,
        IntPtr collection,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string label,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string password,
        IntPtr cancellable,
        out IntPtr error);

    [DllImport(LibSecret)]
    private static extern int secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [DllImport(LibSecret)]
    private static extern void secret_password_free(IntPtr password);

    [DllImport(LibSecret)]
    private static extern IntPtr secret_password_searchv_sync(
        IntPtr schema, IntPtr attributes, int flags, IntPtr cancellable, out IntPtr error);

    [DllImport(LibGlib)]
    private static extern void g_list_free_full(IntPtr list, IntPtr freeFunction);

    [DllImport(LibGlib)]
    private static extern IntPtr g_hash_table_new(IntPtr hashFunction, IntPtr equalFunction);

    [DllImport(LibGlib)]
    private static extern void g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);

    [DllImport(LibGlib)]
    private static extern void g_hash_table_unref(IntPtr table);

    [DllImport(LibGlib)]
    private static extern void g_error_free(IntPtr error);
}

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Badlook.UI.Services;

internal static class OpenedAttachments
{
    internal static string DirectoryFor(string databasePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "OpenedAttachments");

    public static async Task<string> WriteAsync(string databasePath, string extension, byte[] content)
    {
        var root = DirectoryFor(databasePath);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(root);
        else
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (IsLink(root)) throw new IOException();

        var path = Path.Combine(root, $"attachment-{Guid.NewGuid():N}{extension.ToLowerInvariant()}");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var file = new FileStream(path, options);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryDelete(path);
        await file.WriteAsync(content);
        return path;
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    // Never scan the shared temp directory or recurse into other directories.
    public static void Clean(string databasePath)
    {
        var root = DirectoryFor(databasePath);
        try
        {
            if (!Directory.Exists(root) || IsLink(root)) return;
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (var path in Directory.EnumerateFiles(root, "attachment-*").Take(512))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (name.StartsWith("attachment-", StringComparison.Ordinal) &&
                    Guid.TryParseExact(name.AsSpan("attachment-".Length), "N", out _) &&
                    Path.GetExtension(path) is ".pdf" or ".jpg" or ".jpeg" or ".png" or ".gif" or ".txt" &&
                    File.GetLastWriteTimeUtc(path) < cutoff)
                    TryDelete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!IsLink(Path.GetDirectoryName(path)!) && !IsLink(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

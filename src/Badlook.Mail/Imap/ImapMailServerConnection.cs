using Badlook.Core.Mail;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using ImapMailFolder = MailKit.IMailFolder;

namespace Badlook.Mail.Imap;

internal sealed class ImapMailServerConnection : IMailServerConnection
{
    private readonly ImapClient _client;

    public ImapMailServerConnection(ImapClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(CancellationToken cancellationToken = default)
    {
        var folders = new List<RemoteMailFolder>();

        // Inbox is special in IMAP and may not be listed under the personal namespace
        var inbox = _client.Inbox;
        if (inbox == null)
            return folders;

        folders.Add(new RemoteMailFolder(inbox.Name, inbox.FullName, MailFolderRole.Inbox));

        // A one-level LIST misses mail filed under INBOX and children of non-selectable parents.
        var seen = new HashSet<string>(StringComparer.Ordinal) { inbox.FullName };
        foreach (var personalNamespace in _client.PersonalNamespaces)
        {
            var listed = await _client.GetFoldersAsync(personalNamespace, StatusItems.None, false, cancellationToken);
            foreach (var folder in listed)
            {
                if ((folder.Attributes & (FolderAttributes.Inbox | FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0
                    || !seen.Add(folder.FullName))
                    continue;

                folders.Add(new RemoteMailFolder(folder.Name, folder.FullName, MapFolderRole(folder)));
            }
        }

        return folders;
    }

    public async Task<RemoteFolderState?> GetFolderStateAsync(
        string folderFullName,
        MailFolderSyncState? since,
        CancellationToken cancellationToken = default)
    {
        var imapFolder = await GetFolderAsync(folderFullName, cancellationToken);

        if (imapFolder.Attributes.HasFlag(FolderAttributes.NoSelect))
        {
            Console.WriteLine("  Skipping folder - folder cannot be selected");
            return null;
        }

        await imapFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

        try
        {
            var supportsModSeq = imapFolder.Supports(FolderFeature.ModSequences) && imapFolder.HighestModSeq > 0;
            ulong? highestModSeq = supportsModSeq ? imapFolder.HighestModSeq : null;

            var uids = await imapFolder.SearchAsync(SearchQuery.All, cancellationToken);

            // Only ask for changed flags when the checkpoint belongs to this UIDVALIDITY
            ulong? changedSince = since is { HighestModSeq: { } sinceModSeq } &&
                                  since.UidValidity == imapFolder.UidValidity &&
                                  supportsModSeq
                ? sinceModSeq
                : null;

            // Nothing changed since the checkpoint if its modseq is still the folder's highest
            var unchangedSinceCheckpoint = changedSince != null && changedSince == highestModSeq;

            var flags = new List<MessageFlagState>();
            if (imapFolder.Count > 0 && !unchangedSinceCheckpoint)
            {
                var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags);
                if (changedSince != null)
                {
                    request.ChangedSince = changedSince.Value;
                }

                var summaries = await imapFolder.FetchAsync(UniqueIdRange.All, request, cancellationToken);
                flags.AddRange(summaries.Select(summary => new MessageFlagState(
                    summary.UniqueId.Id,
                    summary.Flags?.HasFlag(MessageFlags.Seen) ?? false,
                    summary.Flags?.HasFlag(MessageFlags.Flagged) ?? false)));
            }

            return new RemoteFolderState(
                imapFolder.UidValidity,
                highestModSeq,
                uids.Select(uid => uid.Id).ToList(),
                flags,
                FlagsAreChangesOnly: changedSince != null);
        }
        finally
        {
            await imapFolder.CloseAsync(false, cancellationToken);
        }
    }

    public async IAsyncEnumerable<RemoteMailMessage> FetchMessagesAsync(
        string folderFullName, uint expectedValidity,
        IReadOnlyCollection<uint> uids,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default,
        bool manual = false)
    {
        if (uids.Count == 0)
            yield break;

        var folder = await GetFolderAsync(folderFullName, cancellationToken);
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        try
        {
            CheckGeneration(folder.UidValidity, expectedValidity);
            if (manual && uids.Count != 1)
                throw new InvalidOperationException("The folder changed. Sync again.");

            var ids = uids.Select(uid => new UniqueId(uid)).ToList();
            var summaries = (await folder.FetchAsync(ids, MessageSummaryItems.Flags | MessageSummaryItems.UniqueId |
                MessageSummaryItems.Size | MessageSummaryItems.Envelope, cancellationToken))
                .ToDictionary(s => s.UniqueId);
            foreach (var id in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!summaries.TryGetValue(id, out var summary))
                    continue;

                RemoteMailMessage message;
                try
                {
                    message = await DownloadAsync(summary, manual,
                        count => folder.GetStreamAsync(id, 0, count, cancellationToken, new TransferLimit(count)),
                        cancellationToken);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    Console.WriteLine($"Message download failed ({ex.GetType().Name}).");
                    continue;
                }
                yield return message;
            }
        }
        finally
        {
            await folder.CloseAsync(false, cancellationToken);
        }
    }

    private sealed class TransferLimit(int limit) : ITransferProgress
    {
        public void Report(long transferred, long totalSize) => Report(transferred);

        public void Report(long transferred)
        {
            if (transferred > limit)
                throw new InvalidDataException("Message exceeded the requested range.");
        }
    }

    private static readonly MimeKit.ParserOptions ParserOptions = new() { MaxMimeDepth = 32, MaxAddressGroupDepth = 8 };

    internal const int AutomaticLimit = 25 * 1024 * 1024;
    internal const int ManualLimit = 50 * 1024 * 1024;

    internal static async Task<RemoteMailMessage> DownloadAsync(IMessageSummary summary, bool manual,
        Func<int, Task<Stream>> fetch, CancellationToken token)
    {
        var limit = manual ? ManualLimit : AutomaticLimit;
        var uid = summary.UniqueId.Id;
        var seen = summary.Flags?.HasFlag(MessageFlags.Seen) == true;
        var flagged = summary.Flags?.HasFlag(MessageFlags.Flagged) == true;
        if (summary.Size <= limit || (manual && summary.Size == null))
        {
            try
            {
                // Request one extra byte so a truncated MIME message is never treated as complete.
                using var stream = await fetch(limit + 1);
                if (stream.Length <= limit && (summary.Size == null || stream.Length == summary.Size))
                {
                    using var mime = await MimeKit.MimeMessage.LoadAsync(
                        ParserOptions, stream, MimeKit.MimeContentStorage.Source, token);
                    return MimeMessageMapper.ToRemoteMessage(uid, mime, seen, flagged, token);
                }
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or ArgumentException)
            {
                return Placeholder("This message could not be decoded within the safety limits.", false);
            }
        }

        return summary.Size > ManualLimit || manual
            ? Placeholder("Message unavailable. Check the original on the mail server.", false)
            : Placeholder("Message not downloaded automatically.", true);

        RemoteMailMessage Placeholder(string notice, bool deferred)
        {
            var envelope = summary.Envelope;
            var sender = envelope?.From.Mailboxes.FirstOrDefault();
            EmailAddress.TryCreate(sender?.Address, sender?.Name, out var from);
            return new RemoteMailMessage(uid, envelope?.MessageId ?? Guid.NewGuid().ToString(),
                envelope?.Subject ?? "(No subject)", from ?? EmailAddress.UnknownSender,
                envelope?.Date ?? DateTimeOffset.UnixEpoch, seen, flagged, false, notice, notice, null,
                ListUnsubscribe: "", ListUnsubscribePost: "", Download: deferred ? MessageDownload.Deferred : MessageDownload.Unavailable);
        }
    }

    public async Task<IReadOnlyList<MailingListHeaders>> FetchListHeadersAsync(
        string folderFullName, uint expectedValidity,
        IReadOnlyCollection<uint> uids,
        CancellationToken cancellationToken = default)
    {
        if (uids.Count == 0)
            return [];

        var imapFolder = await GetFolderAsync(folderFullName, cancellationToken);
        await imapFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);

        try
        {
            CheckGeneration(imapFolder.UidValidity, expectedValidity);
            // BODY.PEEK[HEADER.FIELDS (...)]: two header lines per message, and nothing gets marked as read
            var request = new FetchRequest(MessageSummaryItems.UniqueId)
            {
                Headers = new HeaderSet(MimeMessageMapper.ListHeaderNames),
            };
            var summaries = await imapFolder.FetchAsync(uids.Select(uid => new UniqueId(uid)).ToList(), request, cancellationToken);

            return summaries
                .Where(summary => summary.Headers != null)
                .Select(summary => MimeMessageMapper.ToListHeaders(summary.UniqueId.Id, summary.Headers!))
                .ToList();
        }
        finally
        {
            await imapFolder.CloseAsync(false, cancellationToken);
        }
    }

    public async Task AppendAsync(
        string folderFullName,
        byte[] rawMessage,
        bool isRead,
        CancellationToken cancellationToken = default)
    {
        var imapFolder = await GetFolderAsync(folderFullName, cancellationToken);

        using var stream = new MemoryStream(rawMessage);
        var mimeMessage = await MimeKit.MimeMessage.LoadAsync(stream, cancellationToken);
        var request = new AppendRequest(mimeMessage, isRead ? MessageFlags.Seen : MessageFlags.None);
        await imapFolder.AppendAsync(request, cancellationToken);
    }

    public async Task SetReadStateAsync(
        string folderFullName, uint expectedValidity,
        uint uid,
        bool isRead,
        CancellationToken cancellationToken = default)
    {
        var imapFolder = await GetFolderAsync(folderFullName, cancellationToken);
        await imapFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);

        try
        {
            CheckGeneration(imapFolder.UidValidity, expectedValidity);
            var uniqueId = new UniqueId(uid);
            if (isRead)
            {
                await imapFolder.AddFlagsAsync(uniqueId, MessageFlags.Seen, true, cancellationToken);
            }
            else
            {
                await imapFolder.RemoveFlagsAsync(uniqueId, MessageFlags.Seen, true, cancellationToken);
            }
        }
        finally
        {
            await imapFolder.CloseAsync(false, cancellationToken);
        }
    }

    public async Task<MessageMoveResult> MoveAsync(
        string sourceFolderFullName, uint expectedValidity,
        uint uid,
        string targetFolderFullName,
        CancellationToken cancellationToken = default)
    {
        var source = await GetFolderAsync(sourceFolderFullName, cancellationToken);
        var target = await GetFolderAsync(targetFolderFullName, cancellationToken);
        await source.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        try
        {
            CheckGeneration(source.UidValidity, expectedValidity);
            var uniqueId = new UniqueId(uid);
            if (!await ContainsAsync(source, uniqueId, cancellationToken))
                return new MessageMoveResult(false, null);

            // MailKit emulates MOVE with COPY + deletion on older servers.
            if (!_client.Capabilities.Contains(ImapCapability.Move))
                RequireTargetedExpunge(_client.Capabilities.Contains(ImapCapability.UidPlus));
            var newUid = await source.MoveToAsync(uniqueId, target, cancellationToken);
            return new MessageMoveResult(true, newUid?.Id, newUid?.Validity ?? 0);
        }
        finally
        {
            await source.CloseAsync(false, cancellationToken);
        }
    }

    public async Task<bool> DeleteMessageAsync(string folderFullName, uint expectedValidity, uint uid, CancellationToken cancellationToken = default)
    {
        var folder = await GetFolderAsync(folderFullName, cancellationToken);
        await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        try
        {
            CheckGeneration(folder.UidValidity, expectedValidity);
            if (!await ContainsAsync(folder, new UniqueId(uid), cancellationToken))
                return false;

            await DeleteUidsAsync(folder, [uid], cancellationToken);
            return true;
        }
        finally
        {
            await folder.CloseAsync(false, cancellationToken);
        }
    }

    public async Task<RemoteMailFolder> CreateFolderAsync(string name, MailFolderRole role, CancellationToken cancellationToken = default)
    {
        var personalNamespace = _client.PersonalNamespaces.FirstOrDefault()
                                ?? throw new InvalidOperationException("The server has no personal folder namespace.");
        var root = await _client.GetFolderAsync(personalNamespace.Path, cancellationToken);

        // It may already be there (made elsewhere and not synced yet)
        var folder = await TryGetSubfolderAsync(root, name, cancellationToken);
        if (folder == null)
        {
            // Servers with CREATE-SPECIAL-USE can mark the new folder's role themselves
            folder = SpecialUse(role) is { } use && _client.Capabilities.Contains(ImapCapability.CreateSpecialUse)
                ? await root.CreateAsync(name, [use], cancellationToken)
                : await root.CreateAsync(name, true, cancellationToken);
        }

        if (folder == null)
            throw new InvalidOperationException($"The server did not create the folder {name}.");

        // Webmail often only shows subscribed folders
        await folder.SubscribeAsync(cancellationToken);
        return new RemoteMailFolder(folder.Name, folder.FullName, MapFolderRole(folder));
    }

    private static async Task<ImapMailFolder?> TryGetSubfolderAsync(ImapMailFolder root, string name, CancellationToken cancellationToken)
    {
        var subfolders = await root.GetSubfoldersAsync(false, cancellationToken);
        return subfolders.FirstOrDefault(folder => string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<bool> ContainsAsync(ImapMailFolder folder, UniqueId uid, CancellationToken cancellationToken)
    {
        var found = await folder.SearchAsync(SearchQuery.Uids([uid]), cancellationToken);
        return found.Count > 0;
    }

    private static SpecialFolder? SpecialUse(MailFolderRole role) => role switch
    {
        MailFolderRole.Archive => SpecialFolder.Archive,
        MailFolderRole.Trash => SpecialFolder.Trash,
        MailFolderRole.Sent => SpecialFolder.Sent,
        MailFolderRole.Drafts => SpecialFolder.Drafts,
        MailFolderRole.Spam => SpecialFolder.Junk,
        _ => null,
    };

    public async Task<DraftSaveResult> SaveDraftAsync(
        string folderFullName, uint expectedValidity,
        OutgoingMailMessage message,
        Guid draftId,
        uint? replacesUid,
        CancellationToken cancellationToken = default)
    {
        var imapFolder = await GetFolderAsync(folderFullName, cancellationToken);

        await imapFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        try
        {
            CheckGeneration(imapFolder.UidValidity, expectedValidity);
            // Without targeted cleanup, keep the draft local instead of appending on every retry.
            RequireTargetedExpunge(_client.Capabilities.Contains(ImapCapability.UidPlus));
            var copies = await FindDraftCopiesAsync(imapFolder, draftId, cancellationToken);
            using var mimeMessage = MimeMessageMapper.ToDraftMimeMessage(message, draftId);
            var request = new AppendRequest(mimeMessage, MessageFlags.Draft | MessageFlags.Seen);
            var newUid = await imapFolder.AppendAsync(request, cancellationToken);
            CheckGeneration(imapFolder.UidValidity, expectedValidity);
            if (newUid is not { } appended || appended.Validity != expectedValidity)
                throw new InvalidOperationException("Draft append was not confirmed in this folder.");
            var keep = appended.Id;
            var remove = copies.Where(uid => uid != keep).ToList();
            if (replacesUid is { } replaced && replaced != keep && !remove.Contains(replaced))
            {
                remove.Add(replaced);
            }

            await DeleteUidsAsync(imapFolder, remove, cancellationToken);
            return new DraftSaveResult(keep, remove);
        }
        finally
        {
            await imapFolder.CloseAsync(false, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<uint>> DeleteDraftAsync(
        string folderFullName, uint expectedValidity,
        Guid draftId,
        uint? uid,
        CancellationToken cancellationToken = default)
    {
        var imapFolder = await GetFolderAsync(folderFullName, cancellationToken);
        await imapFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
        try
        {
            CheckGeneration(imapFolder.UidValidity, expectedValidity);
            var remove = await FindDraftCopiesAsync(imapFolder, draftId, cancellationToken);
            if (uid is { } extra && !remove.Contains(extra))
            {
                remove.Add(extra);
            }

            await DeleteUidsAsync(imapFolder, remove, cancellationToken);
            return remove;
        }
        finally
        {
            await imapFolder.CloseAsync(false, cancellationToken);
        }
    }

    private static async Task<List<uint>> FindDraftCopiesAsync(
        ImapMailFolder imapFolder,
        Guid draftId,
        CancellationToken cancellationToken)
    {
        var uids = await imapFolder.SearchAsync(
            SearchQuery.HeaderContains(Draft.ServerHeader, draftId.ToString("D")),
            cancellationToken);
        return uids.Select(uid => uid.Id).ToList();
    }

    private async Task DeleteUidsAsync(ImapMailFolder imapFolder, IReadOnlyList<uint> uids, CancellationToken cancellationToken)
    {
        if (uids.Count == 0)
            return;

        RequireTargetedExpunge(_client.Capabilities.Contains(ImapCapability.UidPlus));
        var uniqueIds = uids.Select(uid => new UniqueId(uid)).ToList();
        await imapFolder.AddFlagsAsync(uniqueIds, MessageFlags.Deleted, true, cancellationToken);

        await imapFolder.ExpungeAsync(uniqueIds, cancellationToken);
    }

    internal static void RequireTargetedExpunge(bool supported)
    {
        if (!supported)
            throw new NotSupportedException("The server cannot safely remove individual messages.");
    }

    internal static void CheckGeneration(uint actual, uint expected)
    {
        if (expected == 0 || expected != actual)
            throw new InvalidOperationException("The folder generation has changed or is unknown.");
    }

    private async Task<ImapMailFolder> GetFolderAsync(string fullName, CancellationToken cancellationToken)
    {
        var inbox = _client.Inbox;
        if (inbox != null && string.Equals(inbox.FullName, fullName, StringComparison.OrdinalIgnoreCase))
            return inbox;

        return await _client.GetFolderAsync(fullName, cancellationToken);
    }

    private static MailFolderRole MapFolderRole(ImapMailFolder imapFolder)
    {
        if (imapFolder.Attributes.HasFlag(FolderAttributes.Inbox))
            return MailFolderRole.Inbox;
        if (imapFolder.Attributes.HasFlag(FolderAttributes.Sent))
            return MailFolderRole.Sent;
        if (imapFolder.Attributes.HasFlag(FolderAttributes.Archive))
            return MailFolderRole.Archive;
        if (imapFolder.Attributes.HasFlag(FolderAttributes.Drafts))
            return MailFolderRole.Drafts;
        if (imapFolder.Attributes.HasFlag(FolderAttributes.Trash))
            return MailFolderRole.Trash;
        if (imapFolder.Attributes.HasFlag(FolderAttributes.Junk))
            return MailFolderRole.Spam;

        return MailFolderRole.Unknown;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_client.IsConnected)
            {
                await _client.DisconnectAsync(true);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"IMAP disconnect failed: {ex.GetType().Name}");
        }
        finally
        {
            _client.Dispose();
        }
    }
}

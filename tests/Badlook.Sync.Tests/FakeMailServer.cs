using Badlook.Core.Accounts;
using Badlook.Core.Mail;

namespace Badlook.Sync.Tests;

/// <summary>
/// In-memory IMAP stand-in. Every flag change bumps the folder's modseq, like CONDSTORE.
/// </summary>
internal sealed class FakeMailServer : IMailServerConnector
{
    public FakeFolder Inbox { get; } = new("INBOX", "INBOX", MailFolderRole.Inbox);

    /// <summary>
    /// Drafts folder; only used by the draft tests, so it is not listed to sync.
    /// </summary>
    public FakeDraftsFolder Drafts { get; } = new();

    /// <summary>
    /// Whether APPEND reports the new UID (UIDPLUS).
    /// </summary>
    public bool SupportsUidPlus { get; set; } = true;

    /// <summary>Runs once a draft is stored, before its old copies go and the client hears back.</summary>
    public Func<Task>? AfterDraftAppend { get; set; }

    /// <summary>Runs as a Seen change reaches the server, before it is applied.</summary>
    public Func<bool, Task>? BeforeSetRead { get; set; }

    /// <summary>The folder list comes back without the inbox, like a partial answer.</summary>
    public bool ListWithoutInbox { get; set; }

    /// <summary>Every Seen value stored, in order.</summary>
    public List<bool> StoredReadStates { get; } = [];

    /// <summary>Runs as a move reaches the server, before it is applied.</summary>
    public Func<Task>? BeforeMove { get; set; }
    public uint MoveTargetValidity { get; set; } = 1;

    /// <summary>
    /// More folders to list besides the inbox (they hold no messages).
    /// </summary>
    public List<RemoteMailFolder> ExtraFolders { get; } = [];

    /// <summary>
    /// Inbox messages moved away, as (target folder, old UID, new UID).
    /// </summary>
    public List<(string Target, uint Uid, uint NewUid)> Moved { get; } = [];

    public List<uint> DeletedForGood { get; } = [];

    public List<string> CreatedFolders { get; } = [];

    /// <summary>
    /// Whether a folder created by Badlook gets its role from the server (CREATE-SPECIAL-USE).
    /// </summary>
    public bool SupportsCreateSpecialUse { get; set; }

    public string? FailedFolder { get; set; }

    public bool FailMoves { get; set; }

    private uint _nextMovedUid = 500;

    /// <summary>
    /// Attachments of inbox messages, by UID; delivered with the message when it is fetched.
    /// </summary>
    public Dictionary<uint, IReadOnlyList<AttachmentData>> InboxAttachments { get; } = [];

    public bool SupportsCondStore { get; set; } = true;

    public List<MailFolderSyncState?> RequestedCheckpoints { get; } = [];

    public HashSet<uint> Deferred { get; } = [];

    public List<IReadOnlyCollection<uint>> FetchedUidBatches { get; } = [];
    public Action? BeforeInboxMessage { get; set; }

    /// <summary>Inbox messages' List-Unsubscribe and List-Unsubscribe-Post headers; others have none.</summary>
    public Dictionary<uint, (string Unsubscribe, string Post)> InboxListHeaders { get; } = [];

    public uint? OmitListHeadersFor { get; set; }
    public bool FailDispose { get; set; }
    public int DisposeAttempts { get; private set; }

    /// <summary>UID batches asked for by header-only fetches.</summary>
    public List<IReadOnlyCollection<uint>> ListHeaderFetches { get; } = [];

    public List<(string FolderFullName, byte[] RawMessage, bool IsRead)> AppendedMessages { get; } = [];

    public bool CancelAppend { get; set; }
    public bool FailAppend { get; set; }

    /// <summary>
    /// Makes connecting fail, as when offline.
    /// </summary>
    public bool Offline { get; set; }

    /// <summary>
    /// Thrown by <see cref="ConnectAsync"/>, e.g. a login failure.
    /// </summary>
    public Exception? ConnectError { get; set; }

    public bool FailSetFlags { get; set; }

    public int SetFlagCalls { get; private set; }

    public Task<IMailServerConnection> ConnectAsync(
        MailAccount account,
        AccountCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        if (Offline)
            throw new IOException("Network unreachable");

        if (ConnectError != null)
            throw ConnectError;

        return Task.FromResult<IMailServerConnection>(new Connection(this));
    }

    private MailingListHeaders ListHeadersOf(uint uid) =>
        InboxListHeaders.TryGetValue(uid, out var headers)
            ? new MailingListHeaders(uid, headers.Unsubscribe, headers.Post)
            : new MailingListHeaders(uid, string.Empty, string.Empty);

    internal sealed class FakeFolder(string name, string fullName, MailFolderRole role)
    {
        public string Name { get; } = name;
        public string FullName { get; } = fullName;
        public MailFolderRole Role { get; } = role;
        public uint UidValidity { get; set; } = 1000;
        public ulong HighestModSeq { get; private set; } = 1;
        public SortedDictionary<uint, FakeMessage> Messages { get; } = [];

        public void Add(uint uid, bool isRead = false, bool isFlagged = false)
        {
            Messages[uid] = new FakeMessage(uid, isRead, isFlagged, ++HighestModSeq);
        }

        public void SetFlags(uint uid, bool isRead, bool isFlagged)
        {
            Messages[uid] = new FakeMessage(uid, isRead, isFlagged, ++HighestModSeq);
        }

        public void Delete(uint uid)
        {
            Messages.Remove(uid);
            HighestModSeq++;
        }

        public void ResetUidValidity(uint uidValidity, params uint[] uids)
        {
            UidValidity = uidValidity;
            Messages.Clear();
            foreach (var uid in uids)
            {
                Add(uid);
            }
        }
    }

    internal sealed record FakeMessage(uint Uid, bool IsRead, bool IsFlagged, ulong ModSeq);

    internal sealed class FakeDraftsFolder
    {
        public const string FullName = "INBOX.Drafts";

        private uint _nextUid = 1;

        public SortedDictionary<uint, FakeDraft> Messages { get; } = [];

        public uint Add(Guid? draftId, OutgoingMailMessage message)
        {
            var uid = _nextUid++;
            Messages[uid] = new FakeDraft(uid, draftId, message);
            return uid;
        }
    }

    /// <param name="DraftId">Badlook's draft tag; null for a draft written in another mail program.</param>
    internal sealed record FakeDraft(uint Uid, Guid? DraftId, OutgoingMailMessage Message);

    private sealed class Connection(FakeMailServer server) : IMailServerConnection
    {
        public Task<IReadOnlyList<RemoteMailFolder>> ListFoldersAsync(CancellationToken cancellationToken = default)
        {
            var inbox = server.Inbox;
            return Task.FromResult<IReadOnlyList<RemoteMailFolder>>(server.ListWithoutInbox
                ? [.. server.ExtraFolders]
                : [new RemoteMailFolder(inbox.Name, inbox.FullName, inbox.Role), .. server.ExtraFolders]);
        }

        private void CheckGeneration(string name, uint expected)
        {
            var actual = name == server.Inbox.FullName ? server.Inbox.UidValidity : 1u;
            if (expected == 0 || expected != actual)
                throw new InvalidOperationException("Folder generation changed.");
        }

        public Task<RemoteFolderState?> GetFolderStateAsync(
            string folderFullName,
            MailFolderSyncState? since,
            CancellationToken cancellationToken = default)
        {
            if (server.FailedFolder == folderFullName)
                throw new IOException("Folder unavailable");
            // Extra folders only hold what was moved into them
            if (folderFullName != server.Inbox.FullName)
            {
                var moved = server.Moved.Where(move => move.Target == folderFullName).Select(move => move.NewUid).ToList();
                return Task.FromResult<RemoteFolderState?>(new RemoteFolderState(1, null, moved, [], false));
            }

            server.RequestedCheckpoints.Add(since);
            var folder = server.Inbox;

            var useChangedSince = server.SupportsCondStore &&
                                  since is { HighestModSeq: not null } &&
                                  since.UidValidity == folder.UidValidity;

            var flags = folder.Messages.Values
                .Where(message => !useChangedSince || message.ModSeq > since!.HighestModSeq)
                .Select(message => new MessageFlagState(message.Uid, message.IsRead, message.IsFlagged))
                .ToList();

            return Task.FromResult<RemoteFolderState?>(new RemoteFolderState(
                folder.UidValidity,
                server.SupportsCondStore ? folder.HighestModSeq : null,
                folder.Messages.Keys.ToList(),
                flags,
                useChangedSince));
        }

        public async IAsyncEnumerable<RemoteMailMessage> FetchMessagesAsync(
            string folderFullName, uint expectedValidity,
            IReadOnlyCollection<uint> uids,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default,
            bool manual = false)
        {
            CheckGeneration(folderFullName, expectedValidity);
            if (folderFullName == FakeDraftsFolder.FullName)
            {
                foreach (var draft in uids
                    .Where(server.Drafts.Messages.ContainsKey)
                    .Select(uid => ToRemoteDraft(server.Drafts.Messages[uid])))
                    yield return draft;
                yield break;
            }

            server.FetchedUidBatches.Add(uids);
            var messages = uids
                .Select(uid => server.Inbox.Messages[uid])
                .Select(message => new RemoteMailMessage(
                    message.Uid,
                    $"<{server.Inbox.UidValidity}-{message.Uid}@example.com>",
                    $"Message {message.Uid}",
                    new EmailAddress("sender@example.com", "Sender"),
                    DateTimeOffset.UnixEpoch.AddDays(message.Uid),
                    message.IsRead,
                    message.IsFlagged,
                    server.InboxAttachments.ContainsKey(message.Uid),
                    $"Preview {message.Uid}",
                    $"Body {message.Uid}",
                    null,
                    Attachments: server.InboxAttachments.GetValueOrDefault(message.Uid),
                    ListUnsubscribe: server.ListHeadersOf(message.Uid).ListUnsubscribe,
                    ListUnsubscribePost: server.ListHeadersOf(message.Uid).ListUnsubscribePost))
                .ToList();

            await Task.CompletedTask;
            foreach (var item in messages)
            {
                server.BeforeInboxMessage?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                yield return !manual && server.Deferred.Contains(item.Uid)
                    ? item with { BodyText = null, HasAttachments = false, Attachments = null, Download = MessageDownload.Deferred }
                    : item;
            }
        }

        public Task<IReadOnlyList<MailingListHeaders>> FetchListHeadersAsync(
            string folderFullName, uint expectedValidity,
            IReadOnlyCollection<uint> uids,
            CancellationToken cancellationToken = default)
        {
            CheckGeneration(folderFullName, expectedValidity);
            server.ListHeaderFetches.Add(uids);
            return Task.FromResult<IReadOnlyList<MailingListHeaders>>(uids
                .Where(uid => uid != server.OmitListHeadersFor && server.Inbox.Messages.ContainsKey(uid))
                .Select(server.ListHeadersOf)
                .ToList());
        }

        public Task AppendAsync(string folderFullName, byte[] rawMessage, bool isRead, CancellationToken cancellationToken = default)
        {
            if (server.CancelAppend) throw new OperationCanceledException();
            if (server.FailAppend)
                throw new IOException("Append failed");

            server.AppendedMessages.Add((folderFullName, rawMessage, isRead));
            return Task.CompletedTask;
        }

        public async Task SetReadStateAsync(string folderFullName, uint expectedValidity, uint uid, bool isRead, CancellationToken cancellationToken = default)
        {
            CheckGeneration(folderFullName, expectedValidity);
            server.SetFlagCalls++;
            if (server.FailSetFlags)
                throw new IOException("STORE failed");
            if (server.BeforeSetRead is { } beforeSetRead)
                await beforeSetRead(isRead);

            var message = server.Inbox.Messages[uid];
            server.Inbox.SetFlags(uid, isRead, message.IsFlagged);
            server.StoredReadStates.Add(isRead);
        }

        public async Task<MessageMoveResult> MoveAsync(string sourceFolderFullName, uint expectedValidity, uint uid, string targetFolderFullName, CancellationToken cancellationToken = default)
        {
            CheckGeneration(sourceFolderFullName, expectedValidity);
            if (server.FailMoves)
                throw new IOException("MOVE failed");
            if (server.BeforeMove is { } beforeMove)
                await beforeMove();

            if (!server.Inbox.Messages.ContainsKey(uid))
                return new MessageMoveResult(false, null);

            server.Inbox.Delete(uid);
            var newUid = server._nextMovedUid++;
            server.Moved.Add((targetFolderFullName, uid, newUid));
            return new MessageMoveResult(true, server.SupportsUidPlus ? newUid : null, server.MoveTargetValidity);
        }

        public Task<bool> DeleteMessageAsync(string folderFullName, uint expectedValidity, uint uid, CancellationToken cancellationToken = default)
        {
            CheckGeneration(folderFullName, expectedValidity);
            if (!server.SupportsUidPlus) throw new NotSupportedException();
            if (folderFullName == FakeDraftsFolder.FullName)
                return Task.FromResult(server.Drafts.Messages.Remove(uid));
            var found = server.Inbox.Messages.ContainsKey(uid);
            server.Inbox.Delete(uid);
            server.DeletedForGood.Add(uid);
            return Task.FromResult(found);
        }

        public Task<RemoteMailFolder> CreateFolderAsync(string name, MailFolderRole role, CancellationToken cancellationToken = default)
        {
            var folder = new RemoteMailFolder(name, $"INBOX.{name}", server.SupportsCreateSpecialUse ? role : MailFolderRole.Unknown);
            server.CreatedFolders.Add(folder.FullName);
            server.ExtraFolders.Add(folder);
            return Task.FromResult(folder);
        }

        public async Task<DraftSaveResult> SaveDraftAsync(
            string folderFullName, uint expectedValidity,
            OutgoingMailMessage message,
            Guid draftId,
            uint? replacesUid,
            CancellationToken cancellationToken = default)
        {
            CheckGeneration(folderFullName, expectedValidity);
            if (!server.SupportsUidPlus)
                throw new NotSupportedException("No targeted cleanup");
            var drafts = server.Drafts.Messages;
            var uid = server.Drafts.Add(draftId, message);
            if (server.AfterDraftAppend is { } afterAppend)
                await afterAppend();
            var removed = drafts.Values
                .Where(draft => draft.Uid != uid && draft.Uid == replacesUid)
                .Select(draft => draft.Uid)
                .ToList();
            removed.ForEach(old => drafts.Remove(old));

            return new DraftSaveResult(uid, removed);
        }

        private static RemoteMailMessage ToRemoteDraft(FakeDraft draft)
        {
            return new RemoteMailMessage(
                draft.Uid,
                $"<draft-{draft.Uid}@example.com>",
                draft.Message.Subject,
                draft.Message.From,
                DateTimeOffset.UnixEpoch,
                IsRead: true,
                IsFlagged: false,
                HasAttachments: draft.Message.Attachments is { Count: > 0 },
                draft.Message.BodyText,
                draft.Message.BodyText,
                draft.Message.BodyHtml,
                draft.Message.To,
                draft.Message.Cc,
                null,
                draft.Message.References,
                draft.Message.Bcc,
                draft.Message.InReplyTo,
                draft.DraftId,
                draft.Message.Attachments);
        }

        public ValueTask DisposeAsync()
        {
            server.DisposeAttempts++;
            return server.FailDispose
                ? ValueTask.FromException(new IOException("Simulated cleanup failure"))
                : ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Credentials in memory. By default every account has a password, like a fully set-up machine.
/// </summary>
internal sealed class FakeCredentialStore(bool everyAccountHasPassword = true) : ICredentialStore
{
    public Dictionary<string, AccountCredentials> Saved { get; } = [];

    public bool Unavailable { get; set; }
    public bool DeleteFails { get; set; }

    public Task<AccountCredentials?> GetAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        return Task.FromResult(Saved.TryGetValue(Key(account), out var saved)
            ? saved
            : everyAccountHasPassword ? new AccountCredentials("user", "password") : null);
    }

    public Task SaveAsync(MailAccount account, AccountCredentials credentials, CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        Saved[Key(account)] = credentials;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();
        if (DeleteFails) throw new CredentialStoreUnavailableException("Locked");
        Saved.Remove(Key(account));
        return Task.CompletedTask;
    }

    /// <summary>Like the real store: one entry per address and servers.</summary>
    public static string Key(MailAccount account) =>
        $"{account.EmailAddress.NormalizedAddress}#{account.ImapHost.ToLowerInvariant()}:{account.ImapPort}:{account.ImapUseSsl}|{account.SmtpHost.ToLowerInvariant()}:{account.SmtpPort}:{account.SmtpUseSsl}";

    private void ThrowIfUnavailable()
    {
        if (Unavailable)
            throw new CredentialStoreUnavailableException("No keyring");
    }
}

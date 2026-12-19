using Badlook.Core.Mail;
using Badlook.Mail;
using Badlook.Mail.Imap;
using MailKit;
using MimeKit;

namespace Badlook.Sync.Tests;

public sealed class DownloadLimitTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingSender_OnlyRepliesWithExplicitAnswerAddress(bool hasReplyAddress)
    {
        var mime = new MimeMessage { Body = new TextPart("plain") { Text = "Hello" } };
        mime.To.Add(MailboxAddress.Parse("another@example.com"));
        if (hasReplyAddress)
            mime.ReplyTo.Add(MailboxAddress.Parse("reply@example.com"));
        var remote = MimeMessageMapper.ToRemoteMessage(1, mime, false, false);
        var original = RemoteMessageMapping.ToLocal(remote, Guid.NewGuid(), Guid.NewGuid());
        var reply = MailComposer.CreateReply(original, new EmailAddress("me@example.com"), replyAll: true);
        Assert.Equal(hasReplyAddress ? "reply@example.com" : "", reply.To);
        if (!hasReplyAddress)
            Assert.Empty(reply.Cc);
    }

    [Fact]
    public void ImapWritesRequireKnownMatchingGenerationAndScopedExpunge()
    {
        Assert.Throws<InvalidOperationException>(() => ImapMailServerConnection.CheckGeneration(1, 0));
        Assert.Throws<InvalidOperationException>(() => ImapMailServerConnection.CheckGeneration(2, 1));
        ImapMailServerConnection.CheckGeneration(1, 1);
        Assert.Throws<NotSupportedException>(() => ImapMailServerConnection.RequireTargetedExpunge(false));
        ImapMailServerConnection.RequireTargetedExpunge(true);
    }

    [Theory]
    [InlineData(null, false, MessageDownload.Deferred)]
    [InlineData(ImapMailServerConnection.AutomaticLimit + 1, false, MessageDownload.Deferred)]
    [InlineData(ImapMailServerConnection.ManualLimit + 1, true, MessageDownload.Unavailable)]
    public async Task SkipsBodyBeforeFetch(int? size, bool manual, MessageDownload expected)
    {
        var summary = new MessageSummary(0) { UniqueId = new UniqueId(1), Size = (uint?)size,
            Envelope = new Envelope { Subject = "Report" } };
        var message = await ImapMailServerConnection.DownloadAsync(summary, manual,
            _ => throw new Xunit.Sdk.XunitException("Unexpected body request"), default);
        Assert.Equal(expected, message.Download);
        Assert.Equal("Report", message.Subject);
        Assert.False(message.HasAttachments);
    }

    [Fact]
    public async Task PartialFetchIsBoundedAndTruncatedMessagesAreNotParsed()
    {
        var bytes = "Subject: Report\r\n\r\nHello"u8.ToArray();
        var summary = new MessageSummary(0) { UniqueId = new UniqueId(1), Size = (uint)bytes.Length };
        var message = await ImapMailServerConnection.DownloadAsync(summary, false, count =>
        {
            Assert.Equal(ImapMailServerConnection.AutomaticLimit + 1, count);
            return Task.FromResult<Stream>(new MemoryStream(bytes));
        }, default);
        Assert.Equal("Hello", message.BodyText);
        summary.Size++;
        var incomplete = await ImapMailServerConnection.DownloadAsync(summary, false,
            _ => Task.FromResult<Stream>(new MemoryStream(bytes)), default);
        Assert.Equal(MessageDownload.Deferred, incomplete.Download);
    }

    [Fact]
    public void AttachmentBudgetIsSharedAcrossDecodedParts()
    {
        var builder = new BodyBuilder();
        builder.Attachments.Add("a.txt", new byte[4]);
        builder.Attachments.Add("b.txt", new byte[4]);
        using var message = new MimeMessage { Body = builder.ToMessageBody() };
        Assert.Equal(2, MimeMessageMapper.ExtractAttachments(message, default, 8).Count);
        Assert.Throws<InvalidDataException>(() => MimeMessageMapper.ExtractAttachments(message, default, 7));
    }
}

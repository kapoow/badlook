using Badlook.Core.Mail;
using Badlook.Mail;
using Badlook.Mail.Imap;
using MailKit;
using MimeKit;

namespace Badlook.Sync.Tests;

public sealed class DownloadLimitTests
{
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

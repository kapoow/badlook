using Badlook.Core.Mail;

namespace Badlook.Core.Tests;

public sealed class MailComposerTests
{
    private static readonly EmailAddress Me = new("me@example.com", "Me");
    private static readonly EmailAddress Alice = new("alice@example.com", "Alice");
    private static readonly EmailAddress Bob = new("bob@example.com", "Bob");
    private static readonly EmailAddress Carol = new("carol@example.com", "Carol");

    [Fact]
    public void ReplyAll_LegacyUnknownSender_LeavesAllRecipientsEmpty()
    {
        var original = CreateMessage(new EmailAddress("unknown@unknown.com", "Unknown"), to: [Me, Bob]);
        var draft = MailComposer.CreateReply(original, Me, replyAll: true);
        Assert.Empty(draft.To);
        Assert.Empty(draft.Cc);
    }

    [Fact]
    public void QuotesKeepFormattingWithoutResourceReferencesBeforeEditorStarts()
    {
        var original = CreateMessage(Alice, to: [Me]) with
        {
            BodyHtml = """
                <div style="background:url(https://example.com/image)"><strong>Hello</strong>
                <img src="https://example.com/image"><a href="file:///private">local</a>
                <a href="https://example.com/page">page</a></div>
                """
        };
        foreach (var draft in new[] { MailComposer.CreateReply(original, Me, false), MailComposer.CreateForward(original) })
        {
            Assert.Contains("<strong>Hello</strong>", draft.BodyHtml);
            Assert.Contains("https://example.com/page", draft.BodyHtml);
            Assert.DoesNotContain("example.com/image", draft.BodyHtml);
            Assert.DoesNotContain("file:", draft.BodyHtml);
            Assert.DoesNotContain("style=", draft.BodyHtml);
        }
    }

    [Fact]
    public void Reply_GoesToSenderWithReSubjectAndThreadingHeaders()
    {
        var original = CreateMessage(Alice, to: [Me, Bob], references: ["root@example.com"]);

        var draft = MailComposer.CreateReply(original, Me, replyAll: false);

        Assert.Equal("Alice <alice@example.com>", draft.To);
        Assert.Equal(string.Empty, draft.Cc);
        Assert.Equal("Re: Lunch", draft.Subject);
        Assert.Equal("msg-1@example.com", draft.InReplyTo);
        Assert.Equal(["root@example.com", "msg-1@example.com"], draft.References);
    }

    [Fact]
    public void Reply_UsesReplyToWhenPresent()
    {
        var original = CreateMessage(Alice, to: [Me]) with { ReplyTo = [Carol] };

        var draft = MailComposer.CreateReply(original, Me, replyAll: false);

        Assert.Equal("Carol <carol@example.com>", draft.To);
    }

    [Fact]
    public void ReplyAll_CopiesOtherRecipientsButNotMeOrTheSender()
    {
        var original = CreateMessage(Alice, to: [Me, Bob, Alice], cc: [Carol, new EmailAddress("ME@example.com")]);

        var draft = MailComposer.CreateReply(original, Me, replyAll: true);

        Assert.Equal("Alice <alice@example.com>", draft.To);
        Assert.Equal("Bob <bob@example.com>, Carol <carol@example.com>", draft.Cc);
    }

    [Fact]
    public void ReplyToOwnSentMessage_GoesToOriginalRecipients()
    {
        var original = CreateMessage(Me, to: [Bob], cc: [Carol]);

        var draft = MailComposer.CreateReply(original, Me, replyAll: true);

        Assert.Equal("Bob <bob@example.com>", draft.To);
        Assert.Equal("Carol <carol@example.com>", draft.Cc);
    }

    [Theory]
    [InlineData("Re: Lunch", "Re: Lunch")]
    [InlineData("RE: Lunch", "RE: Lunch")]
    [InlineData("Sv: Lunch", "Sv: Lunch")]
    [InlineData("Lunch", "Re: Lunch")]
    public void Reply_DoesNotStackPrefixes(string subject, string expected)
    {
        var original = CreateMessage(Alice, to: [Me]) with { Subject = subject };

        Assert.Equal(expected, MailComposer.CreateReply(original, Me, replyAll: false).Subject);
    }

    [Fact]
    public void Reply_QuotesOriginalBody()
    {
        var original = CreateMessage(Alice, to: [Me]) with { BodyText = "Hi!\r\n\r\n> earlier\r\nBye" };

        var draft = MailComposer.CreateReply(original, Me, replyAll: false);

        Assert.StartsWith("\n\nOn ", draft.Body);
        Assert.Contains("Alice <alice@example.com> wrote:\n> Hi!\n>\n>> earlier\n> Bye\n", draft.Body);
    }

    [Fact]
    public void Forward_IncludesHeadersAndBodyWithoutRecipientsOrThreading()
    {
        var original = CreateMessage(Alice, to: [Me], cc: [Bob]);

        var draft = MailComposer.CreateForward(original);

        Assert.Equal(string.Empty, draft.To);
        Assert.Equal("Fwd: Lunch", draft.Subject);
        Assert.Null(draft.InReplyTo);
        Assert.Contains("---------- Forwarded message ----------\nFrom: Alice <alice@example.com>\n", draft.Body);
        Assert.Contains("To: Me <me@example.com>\nCc: Bob <bob@example.com>\n", draft.Body);
        Assert.EndsWith("\nSee you at noon", draft.Body);
    }

    [Fact]
    public void Reply_QuotesTheOriginalHtmlBelowRoomToWrite()
    {
        var original = CreateMessage(new EmailAddress("anna@example.com", "Anna <A&B>"), to: [Me]) with
        {
            BodyHtml = "<html><head><style>p{}</style></head><body><p>See you <b>at noon</b></p></body></html>",
        };

        var draft = MailComposer.CreateReply(original, Me, replyAll: false);

        Assert.StartsWith("<div><br></div><div><br></div><div>On ", draft.BodyHtml);
        Assert.Contains("Anna &lt;A&amp;B&gt;", draft.BodyHtml);
        Assert.Contains("&lt;anna@example.com&gt; wrote:</div>", draft.BodyHtml);
        Assert.EndsWith("<blockquote type=\"cite\"><p>See you <b>at noon</b></p></blockquote>", draft.BodyHtml);
        Assert.Contains("> See you at noon", draft.Body);
    }

    [Fact]
    public void Reply_ToPlainTextQuotesItAsEscapedLines()
    {
        var original = CreateMessage(Alice, to: [Me]) with { BodyText = "1 < 2\n\nBye" };

        var draft = MailComposer.CreateReply(original, Me, replyAll: false);

        Assert.EndsWith("<blockquote type=\"cite\"><div>1 &lt; 2</div><div><br></div><div>Bye</div></blockquote>", draft.BodyHtml);
    }

    [Fact]
    public void Forward_HtmlHasTheHeadersAndTheOriginalHtml()
    {
        var original = CreateMessage(Alice, to: [Me]) with { BodyHtml = "<body><p>Agenda <i>attached</i></p></body>" };

        var draft = MailComposer.CreateForward(original);

        Assert.Contains("<div>---------- Forwarded message ----------</div><div>From: Alice &lt;alice@example.com&gt;</div>", draft.BodyHtml);
        Assert.Contains("<div>Subject: Lunch</div><div>To: Me &lt;me@example.com&gt;</div>", draft.BodyHtml);
        Assert.EndsWith("<div><br></div><div><p>Agenda <i>attached</i></p></div>", draft.BodyHtml);
    }

    [Fact]
    public void PlainTextBody_FallsBackToHtmlWithoutTagsOrStyles()
    {
        var original = CreateMessage(Alice, to: [Me]) with
        {
            BodyText = null,
            BodyHtml = "<html><head><style>p{color:red}</style></head><body><p>Hello&nbsp;there</p><p>Line&amp;two<br>three</p></body></html>",
        };

        Assert.Equal("Hello there\n\nLine&two\nthree", MailComposer.GetPlainTextBody(original));
    }

    private static MailMessage CreateMessage(
        EmailAddress from,
        IReadOnlyList<EmailAddress> to,
        IReadOnlyList<EmailAddress>? cc = null,
        IReadOnlyList<string>? references = null)
    {
        return new MailMessage(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            "msg-1@example.com",
            "Lunch",
            from,
            DateTimeOffset.Parse("2026-10-13T12:00:00+02:00"),
            true,
            false,
            false,
            "See you at noon",
            "See you at noon",
            null,
            to,
            cc ?? [],
            null,
            references);
    }
}

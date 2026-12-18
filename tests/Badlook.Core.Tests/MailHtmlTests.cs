using Badlook.Core.Mail;

namespace Badlook.Core.Tests;

public sealed class MailHtmlTests
{
    [Fact]
    public void ToText_EditorLinesAndBlankLines()
    {
        var html = "<div>Hi Anna,</div><div><br></div><div>See you <b>Thursday</b>.<br></div>";

        Assert.Equal("Hi Anna,\n\nSee you Thursday.", MailHtml.ToText(html));
    }

    [Fact]
    public void ToText_ParagraphsAreSeparatedByABlankLine()
    {
        var html = "<html><head><style>p{color:red}</style></head><body><p>Hello&nbsp;there</p><p>Line&amp;two<br>three</p></body></html>";

        Assert.Equal("Hello there\n\nLine&two\nthree", MailHtml.ToText(html));
    }

    [Fact]
    public void ToText_Lists()
    {
        var html = "<div>Agenda:</div><ol><li>Budget</li><li>Move<ul><li>Boxes</li></ul></li></ol><div>Thanks</div>";

        Assert.Equal("Agenda:\n1. Budget\n2. Move\n  - Boxes\n\nThanks", MailHtml.ToText(html));
    }

    [Fact]
    public void ToText_QuotesArePrefixedPerLevel()
    {
        var html = "<div>Sure!</div><div>On Tuesday Anna wrote:</div><blockquote><div>Lunch?</div><div><br></div>" +
                   "<blockquote><div>Earlier</div></blockquote></blockquote>";

        Assert.Equal("Sure!\nOn Tuesday Anna wrote:\n> Lunch?\n>\n>> Earlier", MailHtml.ToText(html));
    }

    [Fact]
    public void ToText_LinkAddressFollowsItsText()
    {
        var html = "<div>See <a href=\"https://example.com/plan\">the plan</a> or <a href=\"https://example.com\">example.com</a>," +
                   " mail <a href=\"mailto:anna@example.com\">Anna</a>.</div>";

        Assert.Equal("See the plan <https://example.com/plan> or example.com, mail Anna.", MailHtml.ToText(html));
    }

    [Fact]
    public void ToText_IgnoresScriptsCommentsAndCollapsesWhitespace()
    {
        var html = "<div>\n  One\n  <!-- hidden -->two   three<script>alert(1)</script>\n</div>";

        Assert.Equal("One two three", MailHtml.ToText(html));
    }

    [Fact]
    public void ToText_KeepsPreformattedText()
    {
        Assert.Equal("a  b\n  c", MailHtml.ToText("<pre>a  b\n  c</pre>"));
    }

    [Fact]
    public void FromText_EscapesAndKeepsEveryLine()
    {
        Assert.Equal("<div>1 &lt; 2 &amp; more</div><div><br></div><div>Bye</div>", MailHtml.FromText("1 < 2 & more\r\n\nBye"));
    }

    [Fact]
    public void FromText_RoundTripsThroughToText()
    {
        const string text = "Hi,\n\nTwo lines\nhere";

        Assert.Equal(text, MailHtml.ToText(MailHtml.FromText(text)));
    }

    [Fact]
    public void ExtractBody_TakesTheBodyWithoutStylesScriptsOrInlineImages()
    {
        var html = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>p{}</style></head>" +
                   "<body class=\"x\"><p>Hi</p><img src=\"cid:logo@example\"><img src=\"https://example.com/a.png\">" +
                   "<script>alert(1)</script></body></html>";

        Assert.Equal("<p>Hi</p><img src=\"https://example.com/a.png\">", MailHtml.ExtractBody(html));
    }

    [Fact]
    public void ExtractBody_WithoutBodyTagKeepsTheFragment()
    {
        Assert.Equal("<div>Just a fragment</div>", MailHtml.ExtractBody("  <div>Just a fragment</div>\n"));
    }

    [Fact]
    public void ExtractBody_UndoesToDocument()
    {
        const string body = "<div><b>Hello</b></div><div>World</div>";

        Assert.Equal(body, MailHtml.ExtractBody(MailHtml.ToDocument(body)));
    }

    [Fact]
    public void ToDocument_IsACompleteDocumentInTheMailFont()
    {
        var document = MailHtml.ToDocument("<div>Hi</div>");

        Assert.StartsWith("<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>", document);
        Assert.Contains(MailHtml.BodyStyle, document);
        Assert.Contains("<div>Hi</div>", document);
        Assert.Equal("Hi", MailHtml.ToText(document));
    }
}

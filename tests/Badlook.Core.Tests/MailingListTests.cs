using Badlook.Core.Mail;

namespace Badlook.Core.Tests;

public sealed class MailingListTests
{
    [Fact]
    public void Parse_RejectsWebLinksContainingCredentials() =>
        Assert.Null(MailingList.Parse("<https://person@example.com/unsubscribe>", "List-Unsubscribe=One-Click"));

    [Fact]
    public void Parse_OneClick_NeedsHttpsAndThePostHeader()
    {
        var list = MailingList.Parse(
            "<mailto:leave@lists.example.com?subject=unsubscribe>, <https://example.com/u/abc123>",
            "List-Unsubscribe=One-Click");

        Assert.NotNull(list);
        Assert.Equal(new Uri("https://example.com/u/abc123"), list.OneClickUrl);
        Assert.Equal(new Uri("https://example.com/u/abc123"), list.WebUrl);
        Assert.Equal("leave@lists.example.com", list.CreateMailtoDraft()!.To);
        Assert.True(list.IsOneClick);
    }

    [Theory]
    [InlineData("<https://example.com/u/abc>", "")]
    [InlineData("<https://example.com/u/abc>", "List-Unsubscribe=Maybe")]
    [InlineData("<http://example.com/u/abc>", "List-Unsubscribe=One-Click")]
    public void Parse_WithoutOneClick_KeepsThePageToVisit(string header, string post)
    {
        var list = MailingList.Parse(header, post);

        Assert.NotNull(list);
        Assert.False(list.IsOneClick);
        Assert.NotNull(list.WebUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://example.com/no-brackets")]
    [InlineData("<javascript:alert(1)>, <file:///etc/passwd>, <ftp://example.com/x>")]
    [InlineData("<mailto:?subject=no-address>")]
    public void Parse_NothingUsable_IsNoList(string? header)
    {
        Assert.Null(MailingList.Parse(header, "List-Unsubscribe=One-Click"));
    }

    [Fact]
    public void Parse_FoldedHeader_JoinsTheAddressAgain()
    {
        var list = MailingList.Parse("<https://example.com/u/\r\n  abc123>", "List-Unsubscribe=One-Click");

        Assert.Equal(new Uri("https://example.com/u/abc123"), list!.OneClickUrl);
    }

    [Fact]
    public void Parse_UsesTheFirstAddressOfEachKind()
    {
        var list = MailingList.Parse("<https://first.example.com/u>, <https://second.example.com/u>", null);

        Assert.Equal("first.example.com", list!.WebUrl!.Host);
    }

    [Fact]
    public void CreateMailtoDraft_TakesSubjectAndBodyFromTheAddress()
    {
        var draft = MailingList.Parse("<mailto:leave%2Bnews@example.com?subject=Please%20remove%20me&body=id%3D42+x>", null)!
            .CreateMailtoDraft();

        Assert.NotNull(draft);
        Assert.Equal("leave+news@example.com", draft.To);
        Assert.Equal("Please remove me", draft.Subject);
        Assert.Equal("id=42+x", draft.Body);
    }

    [Fact]
    public void CreateMailtoDraft_DefaultsTheSubject()
    {
        var draft = MailingList.Parse("<mailto:leave@example.com>", null)!.CreateMailtoDraft();

        Assert.Equal("unsubscribe", draft!.Subject);
        Assert.Equal(string.Empty, draft.Body);
    }

    [Fact]
    public void CreateMailtoDraft_NullWithoutMailto()
    {
        Assert.Null(MailingList.Parse("<https://example.com/u>", null)!.CreateMailtoDraft());
    }
}

using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Core.Settings;

namespace Badlook.Core.Tests;

public sealed class NewMessageSenderTests
{
    private static readonly MailAccount Work = CreateAccount("work@example.com");
    private static readonly MailAccount Home = CreateAccount("home@example.com");
    private static readonly MailAccount[] Accounts = [Work, Home];

    [Theory]
    [InlineData(NewMessageSenderMode.SelectedMessage)]
    [InlineData(NewMessageSenderMode.LastUsed)]
    [InlineData(NewMessageSenderMode.FixedAccount)]
    [InlineData(NewMessageSenderMode.Ask)]
    public void InAnAccountsFolder_AlwaysUsesThatAccount(NewMessageSenderMode mode)
    {
        var settings = new AppSettings
        {
            NewMessageSender = mode,
            NewMessageSenderAddress = Work.EmailAddress.Address,
            LastSentFromAddress = Work.EmailAddress.Address,
        };

        Assert.Equal(Home.Id, NewMessageSender.Choose(settings, Accounts, folderAccountId: Home.Id, selectedMessageAccountId: Work.Id));
    }

    [Fact]
    public void SelectedMessage_UsesTheSelectedMessagesAccount()
    {
        var settings = new AppSettings { LastSentFromAddress = Work.EmailAddress.Address };

        Assert.Equal(Home.Id, NewMessageSender.Choose(settings, Accounts, folderAccountId: null, selectedMessageAccountId: Home.Id));
    }

    [Fact]
    public void SelectedMessage_WithNothingSelected_FallsBackToLastUsedThenFirst()
    {
        var withLastUsed = new AppSettings { LastSentFromAddress = Home.EmailAddress.Address };

        Assert.Equal(Home.Id, NewMessageSender.Choose(withLastUsed, Accounts, null, null));
        Assert.Equal(Work.Id, NewMessageSender.Choose(new AppSettings(), Accounts, null, null));
    }

    [Fact]
    public void LastUsed_IgnoresTheSelectedMessage()
    {
        var settings = new AppSettings
        {
            NewMessageSender = NewMessageSenderMode.LastUsed,
            LastSentFromAddress = "HOME@example.com",
        };

        Assert.Equal(Home.Id, NewMessageSender.Choose(settings, Accounts, null, selectedMessageAccountId: Work.Id));
    }

    [Fact]
    public void FixedAccount_UsesThatAccountAndFallsBackWhenItIsGone()
    {
        var settings = new AppSettings
        {
            NewMessageSender = NewMessageSenderMode.FixedAccount,
            NewMessageSenderAddress = Home.EmailAddress.Address,
        };

        Assert.Equal(Home.Id, NewMessageSender.Choose(settings, Accounts, null, selectedMessageAccountId: Work.Id));

        var removed = settings with { NewMessageSenderAddress = "removed@example.com" };
        Assert.Equal(Work.Id, NewMessageSender.Choose(removed, Accounts, null, selectedMessageAccountId: Home.Id));
    }

    [Fact]
    public void Ask_LeavesTheSenderEmpty()
    {
        var settings = new AppSettings
        {
            NewMessageSender = NewMessageSenderMode.Ask,
            LastSentFromAddress = Home.EmailAddress.Address,
        };

        Assert.Null(NewMessageSender.Choose(settings, Accounts, null, selectedMessageAccountId: Work.Id));
    }

    [Fact]
    public void NoAccounts_ReturnsNull()
    {
        Assert.Null(NewMessageSender.Choose(new AppSettings(), [], null, null));
    }

    private static MailAccount CreateAccount(string address)
    {
        return new MailAccount(
            Guid.NewGuid(),
            address,
            new EmailAddress(address),
            "imap.example.com",
            993,
            true,
            "smtp.example.com",
            465,
            true);
    }
}

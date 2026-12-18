using Badlook.Core.Accounts;

namespace Badlook.Core.Tests;

public sealed class MailProviderPresetsTests
{
    [Theory]
    [InlineData("someone@gmail.com")]
    [InlineData("Someone@GoogleMail.com")]
    public void GmailAddresses_GetTheGmailPreset(string address)
    {
        Assert.Same(MailProviderPresets.Gmail, MailProviderPresets.ForAddress(address));
    }

    [Fact]
    public void CustomDomains_HaveNoPresetButAGuess()
    {
        Assert.Null(MailProviderPresets.ForAddress("me@example.org"));

        var guess = MailProviderPresets.GuessForDomain("me@Example.org");
        Assert.Equal("imap.example.org", guess.ImapHost);
        Assert.Equal("smtp.example.org", guess.SmtpHost);
        Assert.Equal((993, 465), (guess.ImapPort, guess.SmtpPort));
    }

    [Fact]
    public void Loopia_UsesItsMailCluster()
    {
        Assert.Equal("mailcluster.loopia.se", MailProviderPresets.Loopia.ImapHost);
        Assert.Equal("mailcluster.loopia.se", MailProviderPresets.Loopia.SmtpHost);
    }
}

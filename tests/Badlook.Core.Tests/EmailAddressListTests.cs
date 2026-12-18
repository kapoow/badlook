using Badlook.Core.Mail;

namespace Badlook.Core.Tests;

public sealed class EmailAddressListTests
{
    [Fact]
    public void TryParse_HandlesBareNamedAndQuotedAddresses()
    {
        var ok = EmailAddressList.TryParse(
            "bob@example.com; Alice <alice@example.com>, \"Doe, Jane\" <jane@example.com>",
            out var addresses,
            out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal(3, addresses.Count);
        Assert.Equal("bob@example.com", addresses[0].Address);
        Assert.Null(addresses[0].DisplayName);
        Assert.Equal("Alice", addresses[1].DisplayName);
        Assert.Equal("Doe, Jane", addresses[2].DisplayName);
        Assert.Equal("jane@example.com", addresses[2].Address);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" , ; ")]
    public void TryParse_EmptyInputGivesNoAddresses(string input)
    {
        Assert.True(EmailAddressList.TryParse(input, out var addresses, out _));
        Assert.Empty(addresses);
    }

    [Fact]
    public void TryParse_ReportsTheInvalidEntry()
    {
        var ok = EmailAddressList.TryParse("good@example.com, not an address", out _, out var error);

        Assert.False(ok);
        Assert.Contains("not an address", error);
    }

    [Fact]
    public void Format_QuotesNamesWithSpecialCharactersAndRoundTrips()
    {
        var addresses = new[]
        {
            new EmailAddress("jane@example.com", "Doe, Jane"),
            new EmailAddress("bob@example.com"),
        };

        var formatted = EmailAddressList.Format(addresses);

        Assert.Equal("\"Doe, Jane\" <jane@example.com>, bob@example.com", formatted);
        Assert.True(EmailAddressList.TryParse(formatted, out var parsed, out _));
        Assert.Equal("Doe, Jane", parsed[0].DisplayName);
        Assert.Equal(addresses, parsed);
    }

    [Fact]
    public void ParseValid_KeepsValidAddressesAndSkipsHalfTypedOnes()
    {
        var addresses = EmailAddressList.ParseValid("\"Doe, Jane\" <jane@example.com>, bob@, carl@example.com; ");

        Assert.Equal(["jane@example.com", "carl@example.com"], addresses.Select(address => address.Address));
        Assert.Equal("Doe, Jane", addresses[0].DisplayName);
    }
}

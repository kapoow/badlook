using Badlook.Core.Mail;

namespace Badlook.Core.Tests;

public sealed class MailSearchTests
{
    [Fact]
    public void QuotesNegationAndLiteralColons()
    {
        var query = MailSearch.Parse("""FROM:"Åsa Berg" -in:trash "monthly report" https://example.com""");
        Assert.Equal(new SearchTerm("from", "Åsa Berg", false), query.Terms[0]);
        Assert.Equal(new SearchTerm("in", "trash", true), query.Terms[1]);
        Assert.Equal(new SearchTerm("", "monthly report", false), query.Terms[2]);
        Assert.Equal(new SearchTerm("", "https://example.com", false), query.Terms[3]);
    }

    [Fact]
    public void RelativeFiltersUseCalendarMonthsAndLocalDates()
    {
        var query = MailSearch.Parse("newer_than:1m older_than:7d", new DateOnly(2024, 3, 31));
        Assert.Equal(new SearchTerm("after", "2024-02-29", false), query.Terms[0]);
        Assert.Equal(new SearchTerm("before", "2024-03-24", false), query.Terms[1]);
    }

    [Theory]
    [InlineData("older_than:0d")]
    [InlineData("newer_than:1z")]
    [InlineData("subject:")]
    [InlineData("from:\"missing quote")]
    [InlineData("is:unknown")]
    [InlineData("before:2026-02-29")]
    [InlineData("has:nope")]
    public void ReportsIncompleteOrInvalidFilters(string input) =>
        Assert.Throws<FormatException>(() => MailSearch.Parse(input));
}

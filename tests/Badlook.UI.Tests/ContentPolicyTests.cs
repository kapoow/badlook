using Badlook.UI.ViewModels;
using Badlook.UI.Views;

namespace Badlook.UI.Tests;

public sealed class ContentPolicyTests
{
    [Theory]
    [InlineData("report.PDF", "application/pdf", true)]
    [InlineData("notes.txt", "text/plain", true)]
    [InlineData("photo.jpg", "application/octet-stream", false)]
    [InlineData("report.pdf.exe", "application/pdf", false)]
    [InlineData("report.docx", "application/msword", false)]
    [InlineData("report.svg", "image/svg+xml", false)]
    [InlineData("report.html", "text/html", false)]
    [InlineData("report.pdf.", "application/pdf", false)]
    [InlineData("../report.pdf", "application/pdf", false)]
    [InlineData("CON.txt", "text/plain", false)]
    [InlineData("file\u202e.txt", "text/plain", false)]
    public void DirectOpeningRequiresSafeNameAndMatchingType(string name, string mime, bool expected) =>
        Assert.Equal(expected, AttachmentFiles.CanOpen(name, mime));

    [Fact]
    public void OpeningAlsoChecksFileContents()
    {
        Assert.True(AttachmentFiles.MatchesContent("report.pdf", "%PDF-1.7"u8));
        Assert.False(AttachmentFiles.MatchesContent("report.pdf", "Hello"u8));
        Assert.False(AttachmentFiles.MatchesContent("report.txt", new byte[8]));
    }

    [Fact]
    public void ImagesMustFitBothIndividualAndRemainingBudget()
    {
        Assert.True(MailHtmlView.FitsImageBudget(400, 300, 120000));
        Assert.False(MailHtmlView.FitsImageBudget(400, 300, 119999));
        Assert.False(MailHtmlView.FitsImageBudget(4000, 4000, 16000000));
        Assert.False(MailHtmlView.FitsImageBudget(int.MaxValue, int.MaxValue, long.MaxValue));
    }
}

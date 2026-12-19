using Badlook.Core.Mail;

namespace Badlook.Core.Tests;

public sealed class RemoteContentTests
{
    [Fact]
    public void DarkReaderRemovesSenderColoursAndStillBlocksRemoteImages()
    {
        const string html = """
            <p style="color:#111111;background-color:#eeeeee">Hello</p>
            <img src="https://example.com/pixel">
            """;
        var dark = RemoteContent.PrepareForDisplay(html, dark: true);
        Assert.Contains("Hello", dark);
        Assert.DoesNotContain("color", dark);
        Assert.DoesNotContain("example.com", dark);
        Assert.Contains("color", RemoteContent.PrepareForDisplay(html));
    }

    [Theory]
    [InlineData("data:image/png;base64,iVBORw0KGgo=")]
    [InlineData("data:image/gif;base64,R0lGODlh")]
    public void MayLoadImage_AllowsImagesInsideTheHtml(string source)
    {
        Assert.True(RemoteContent.MayLoadImage(source));
    }

    [Theory]
    [InlineData("https://example.com/tracker.png")]
    [InlineData("http://example.com/tracker.png")]
    [InlineData("//example.com/tracker.png")]
    [InlineData("file:///etc/passwd")]
    [InlineData("file://server/share/x.png")]
    [InlineData(@"\\server\share\x.png")]
    [InlineData(@"C:\Users\someone\picture.png")]
    [InlineData("/home/someone/picture.png")]
    [InlineData("picture.png")]
    [InlineData("cid:image001@example.com")]
    [InlineData(" data:image/png;base64,AAAA")]
    [InlineData("DATA:IMAGE/png;base64,AAAA")]
    [InlineData("data:image/svg+xml;base64,AAAA")]
    [InlineData("data:text/html,<script>")]
    [InlineData("")]
    [InlineData(null)]
    public void MayLoadImage_BlocksEverythingElse(string? source)
    {
        Assert.False(RemoteContent.MayLoadImage(source));
    }

    [Theory]
    [InlineData("https://example.com/page")]
    [InlineData("http://example.com/page")]
    [InlineData("mailto:someone@example.com")]
    public void MayOpenLink_AllowsWebAndMailLinks(string link)
    {
        Assert.True(RemoteContent.MayOpenLink(link));
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("file:///home/someone/run.sh")]
    [InlineData(@"\\server\share\setup.exe")]
    [InlineData(@"C:\Windows\System32\calc.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-settings:privacy")]
    [InlineData("smb://server/share")]
    [InlineData("ftp://example.com/file")]
    [InlineData("https://person@example.com")]
    [InlineData("relative/page.html")]
    [InlineData("")]
    [InlineData(null)]
    public void MayOpenLink_BlocksEverythingElse(string? link)
    {
        Assert.False(RemoteContent.MayOpenLink(link));
    }

    [Theory]
    [InlineData("https://example.com/logo.png")]
    [InlineData("http://example.com/logo.png")]
    [InlineData("HTTPS://EXAMPLE.COM/logo.png")]
    public void MayLoadRemoteImage_AllowsWebAddresses(string source)
    {
        Assert.True(RemoteContent.MayLoadRemoteImage(source));
    }

    [Theory]
    [InlineData("//example.com/logo.png")]
    [InlineData("https://user:password@example.com/logo.png")]
    [InlineData("file:///etc/passwd")]
    [InlineData(@"\\server\share\x.png")]
    [InlineData("cid:image001@example.com")]
    [InlineData("ftp://example.com/logo.png")]
    [InlineData("logo.png")]
    [InlineData(" https://example.com/logo.png")]
    [InlineData(null)]
    public void MayLoadRemoteImage_BlocksEverythingElse(string? source)
    {
        Assert.False(RemoteContent.MayLoadRemoteImage(source));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:8.8.8.8")]
    public void IsPublicAddress_AllowsInternetAddresses(string address)
    {
        Assert.True(RemoteContent.IsPublicAddress(System.Net.IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("100.101.102.103")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:192.168.1.1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::c0a8:101")]
    [InlineData("2002:c0a8:101::1")]
    [InlineData("2001:db8::1")]
    [InlineData("ff02::1")]
    public void IsPublicAddress_BlocksLocalAndSpecialAddresses(string address)
    {
        Assert.False(RemoteContent.IsPublicAddress(System.Net.IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("""<img src="https://example.com/pixel.gif" width="1">""")]
    [InlineData("""<IMG alt="x" SRC='http://example.com/logo.png'>""")]
    [InlineData("""<div style="background-image: url( 'https://example.com/bg.png')">""")]
    [InlineData("""<td background="https://example.com/bg.png">""")]
    public void HasRemoteImages_FindsThem(string html)
    {
        Assert.True(RemoteContent.HasRemoteImages(html));
    }

    [Theory]
    [InlineData("""<p>Hi <a href="https://example.com">link</a></p>""")]
    [InlineData("""<img src="data:image/png;base64,iVBORw0KGgo=">""")]
    [InlineData("""<img src="cid:image001@example.com">""")]
    [InlineData(null)]
    public void HasRemoteImages_IgnoresLinksAndEmbeddedImages(string? html)
    {
        Assert.False(RemoteContent.HasRemoteImages(html));
    }

    [Fact]
    public void PrepareForDisplay_KeepsRemoteImagesOnlyWhenAllowed()
    {
        const string html = """
            <p><img src="https://example.com/logo.png"><img src="file:///etc/passwd"><img src="//example.com/x.png"></p>
            <div style="background-image: url(https://example.com/bg.png)">x</div>
            """;

        var blocked = RemoteContent.PrepareForDisplay(html);
        var allowed = RemoteContent.PrepareForDisplay(html, allowRemoteImages: true);

        Assert.DoesNotContain("example.com", blocked);
        Assert.Contains("""src="https://example.com/logo.png""", allowed);
        Assert.Contains("https://example.com/bg.png", allowed);
        Assert.DoesNotContain("file:", allowed);
        Assert.DoesNotContain("//example.com/x.png", allowed.Replace("https://example.com", ""));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(allowed, "<img"));
    }

    [Fact]
    public void PrepareForDisplay_DropsBlockedImagesAndKeepsEmbeddedOnes()
    {
        var html = RemoteContent.PrepareForDisplay("""
            <p>a<img src="https://example.com/logo.png" width="50%">b<img width="10">
            <img src="data:image/png;base64,iVBORw0KGgo=" alt="embedded"></p>
            """);

        Assert.DoesNotContain("example.com", html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "<img"));
        Assert.Contains("alt=\"embedded\"", html);
    }

    [Theory]
    [InlineData("""<table width="100%">""")]
    [InlineData("""<table width=" 99% ">""")]
    [InlineData("""<table style="border: 0; width: 100%">""")]
    public void PrepareForDisplay_StartsTextAlignmentInPercentWidthTables(string table)
    {
        var html = RemoteContent.PrepareForDisplay($"""<div align="center">{table}<tr><td>x</td></tr></table></div>""");

        Assert.Contains("text-align: left", html);
    }

    [Theory]
    [InlineData("""<table width="530">""")]
    [InlineData("""<table style="width: 397.5pt">""")]
    [InlineData("""<table style="max-width: 100%">""")]
    public void PrepareForDisplay_LeavesOtherTablesCentred(string table)
    {
        var html = RemoteContent.PrepareForDisplay($"""<div align="center">{table}<tr><td>x</td></tr></table></div>""");

        Assert.DoesNotContain("text-align: left", html);
    }

    [Theory]
    [InlineData("<iframe src=\"https://example.com\"></iframe>")]
    [InlineData("<IFRAME SRC=https://example.com></IFRAME>")]
    [InlineData("<iFrAmE\nsrc=https://example.com>")]
    [InlineData("<iframe\tsrc=https://example.com/>")]
    [InlineData("<İFRAME src=https://example.com>")]
    public void PrepareForDisplay_RemovesFrames(string html)
    {
        var prepared = RemoteContent.PrepareForDisplay(html);

        // No frame tag survives. "<İFRAME" isn't a tag to an HTML parser at all (İ isn't an ASCII letter):
        // it stays as visible text with its "<" escaped, which the renderer shows as text too
        Assert.DoesNotContain("<iframe", prepared, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<İFRAME", prepared, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("src=\"https://example.com", prepared, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("<script>alert(1)</script>", "<script")]
    [InlineData("<img src=\"data:image/png;base64,AAAA\" onerror=\"alert(1)\">", "onerror")]
    [InlineData("<p onclick=\"alert(1)\">x</p>", "onclick")]
    [InlineData("<a href=\"javascript:alert(1)\">x</a>", "javascript")]
    [InlineData("<a href=\"file:///C:/Windows/System32/calc.exe\">x</a>", "calc.exe")]
    [InlineData("<a href=\"\\\\server\\share\\setup.exe\">x</a>", "setup.exe")]
    [InlineData("<img src=\"https://tracker.example/pixel.png\">", "tracker.example")]
    [InlineData("<img src=\"file:///etc/passwd\">", "passwd")]
    [InlineData("<img src=\"cid:image001@example.com\">", "cid:")]
    [InlineData("<p style=\"background-image: url(https://tracker.example/bg.png)\">x</p>", "tracker.example")]
    [InlineData("<style>p { background: url(https://tracker.example/bg.png) }</style><p>x</p>", "tracker.example")]
    [InlineData("<style>@import url(https://tracker.example/x.css);</style>", "tracker.example")]
    [InlineData("<style>@font-face { font-family: X; src: url(https://tracker.example/f.woff) }</style>", "tracker.example")]
    [InlineData("<link rel=\"stylesheet\" href=\"https://tracker.example/s.css\">", "tracker.example")]
    [InlineData("<meta http-equiv=\"refresh\" content=\"0;url=https://tracker.example\">", "tracker.example")]
    [InlineData("<form action=\"https://phish.example\"><input name=\"password\"></form>", "phish.example")]
    [InlineData("<input type=\"password\">", "<input")]
    [InlineData("<object data=\"https://tracker.example/x.swf\"></object>", "tracker.example")]
    [InlineData("<embed src=\"https://tracker.example/x.swf\">", "tracker.example")]
    [InlineData("<svg><image href=\"https://tracker.example/x.png\"/></svg>", "tracker.example")]
    [InlineData("<video poster=\"https://tracker.example/p.png\"></video>", "tracker.example")]
    [InlineData("<table background=\"https://tracker.example/t.png\"><tr><td>x</td></tr></table>", "tracker.example")]
    [InlineData("<div contenteditable=\"true\">x</div>", "contenteditable")]
    [InlineData("<base href=\"https://tracker.example/\">", "tracker.example")]
    public void PrepareForDisplay_RemovesWhatCouldLoadRunOrDeceive(string html, string mustNotRemain)
    {
        var prepared = RemoteContent.PrepareForDisplay(html);

        Assert.DoesNotContain(mustNotRemain, prepared, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PrepareForDisplay_KeepsTheMessageAndItsFormatting()
    {
        const string html = """
            <html><head><style>.title { color: #2563eb; font-weight: bold }</style></head>
            <body>
              <p class="title">Möte på fredag</p>
              <p style="color: red">Hej <b>Bob</b> och <i>Alice</i></p>
              <table><tr><td>Kvartal</td><td>Siffror</td></tr></table>
              <ul><li>ett</li><li>två</li></ul>
              <img src="data:image/png;base64,iVBORw0KGgo=" alt="logo">
              <a href="https://example.com/page">webb</a> <a href="mailto:bob@example.com">mejl</a> <a href="#top">upp</a>
            </body></html>
            """;

        var prepared = RemoteContent.PrepareForDisplay(html);

        Assert.Contains("<style>", prepared, StringComparison.Ordinal);
        Assert.Contains(".title", prepared, StringComparison.Ordinal);
        Assert.Contains("class=\"title\"", prepared, StringComparison.Ordinal);
        Assert.Contains("Möte på fredag", prepared, StringComparison.Ordinal);
        Assert.Contains("<b>Bob</b>", prepared, StringComparison.Ordinal);
        Assert.Contains("<i>Alice</i>", prepared, StringComparison.Ordinal);
        Assert.Contains("style=\"color:", prepared, StringComparison.Ordinal);
        Assert.Contains("<td>Kvartal</td>", prepared, StringComparison.Ordinal);
        Assert.Contains("<li>två</li>", prepared, StringComparison.Ordinal);
        Assert.Contains("src=\"data:image/png;base64,iVBORw0KGgo=\"", prepared, StringComparison.Ordinal);
        Assert.Contains("href=\"https://example.com/page\"", prepared, StringComparison.Ordinal);
        Assert.Contains("href=\"mailto:bob@example.com\"", prepared, StringComparison.Ordinal);
        Assert.Contains("href=\"#top\"", prepared, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<p style=\"color: #2563eb\">x</p>", "#2563eb")]
    [InlineData("<p style=\"color: red\">x</p>", "#ff0000")]
    [InlineData("<style>.a { color: rgb(1, 2, 3) }</style>", "#010203")]
    [InlineData("<p style=\"background-color: rgba(0, 0, 0, 0.5)\">x</p>", "rgba(0, 0, 0, 128)")]
    [InlineData("<p style=\"background-color: rgba(10, 20, 30, 0)\">x</p>", "transparent")]
    public void PrepareForDisplay_WritesColoursTheWayTheRendererReadsThem(string html, string expected)
    {
        var prepared = RemoteContent.PrepareForDisplay(html);

        Assert.Contains(expected, prepared, StringComparison.Ordinal);
        Assert.DoesNotContain(", 1)", prepared, StringComparison.Ordinal);
    }
}

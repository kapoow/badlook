using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Ganss.Xss;

namespace Badlook.Core.Mail;

/// <summary>
/// What HTML mail may make Badlook load or open. Showing a message loads nothing by itself: no remote
/// images (tracking pixels), no external stylesheets, no embedded frames, and nothing from disk or a
/// network share (on Windows a <c>\\server\share</c> path makes an SMB connection that leaks the login hash).
/// Only images inside the HTML itself are shown, and only web and mail links open when clicked.
/// Remote images load only when the reader asks for them, for one message at a time
/// (<c>allowRemoteImages</c>), and then only from public internet addresses (<see cref="IsPublicAddress"/>).
/// </summary>
public static partial class RemoteContent
{
    // Form controls in mail are phishing material; nothing in a message needs them
    private static readonly string[] FormTags =
        ["form", "input", "button", "textarea", "select", "option", "optgroup", "datalist", "fieldset", "legend", "label", "output"];

    private static readonly HtmlSanitizer DarkSanitizer = CreateSanitizer(false, true);
    private static readonly HtmlSanitizer DarkRemoteImagesSanitizer = CreateSanitizer(true, true);
    private static readonly HtmlSanitizer Sanitizer = CreateSanitizer(allowRemoteImages: false);
    private static readonly HtmlSanitizer RemoteImagesSanitizer = CreateSanitizer(allowRemoteImages: true);

    /// <summary>
    /// Only images embedded in the HTML (<c>data:image/...</c>). Matched exactly and case-sensitively,
    /// so it never accepts anything the renderer would treat as a path or URL instead.
    /// </summary>
    public static bool MayLoadImage(string? source) =>
        source is { Length: <= 2_000_000 } &&
        (source.StartsWith("data:image/png;base64,", StringComparison.Ordinal)
         || source.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)
         || source.StartsWith("data:image/gif;base64,", StringComparison.Ordinal)
         || source.StartsWith("data:image/webp;base64,", StringComparison.Ordinal));

    /// <summary>
    /// A remote image the reader may choose to load: an absolute http(s) address without a login in it.
    /// Where it may connect is checked again when it is fetched (<see cref="IsPublicAddress"/>).
    /// </summary>
    public static bool MayLoadRemoteImage(string? source) =>
        source != null
        && (source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        && Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && string.IsNullOrEmpty(uri.UserInfo);

    /// <summary>Whether the message would load anything remote if allowed: images, CSS backgrounds, cell backgrounds.</summary>
    public static bool HasRemoteImages(string? html) => html != null && RemoteImageRegex().IsMatch(html);

    /// <summary>
    /// An address on the public internet. Remote images and unsubscribe requests may only connect to these, so a
    /// message can't make Badlook reach the local network (a router, a printer, a dev server) or the machine itself.
    /// </summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] switch
            {
                0 or 10 or 127 => false,                         // "this network", private, loopback
                100 when bytes[1] is >= 64 and <= 127 => false,  // carrier-grade NAT (also Tailscale)
                169 when bytes[1] == 254 => false,               // link-local, cloud metadata
                172 when bytes[1] is >= 16 and <= 31 => false,   // private
                192 when bytes[1] == 168 => false,               // private
                192 when bytes[1] == 0 && bytes[2] is 0 or 2 => false, // IETF protocol assignments, documentation
                198 when bytes[1] is 18 or 19 => false,          // benchmarking
                198 when bytes[1] == 51 && bytes[2] == 100 => false, // documentation
                203 when bytes[1] == 0 && bytes[2] == 113 => false,  // documentation
                >= 224 => false,                                 // multicast, reserved, broadcast
                _ => true,
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6None)
                || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast
                || address.IsIPv6Teredo || address.IsIPv6UniqueLocal)
                return false;

            // NAT64 and 6to4 embed an IPv4 address that may be a private one; 2001:db8::/32 is documentation
            if ((bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b)
                || (bytes[0] == 0x20 && bytes[1] == 0x02)
                || (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8))
                return false;

            // Only global unicast (2000::/3) is public
            return (bytes[0] & 0xe0) == 0x20;
        }

        return false;
    }

    /// <summary>Web and mail links. Never file paths, network shares, scripts or other schemes.</summary>
    public static bool MayOpenLink(string? link) =>
        link is { Length: <= 8192 } && !link.Any(char.IsControl) && !link.Contains('\\')
        && (MayLoadRemoteImage(link) || (link.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeMailto));

    /// <summary>
    /// HTML ready for the reader. First cleaned against an allowlist (HtmlSanitizer): unknown tags and attributes,
    /// scripts, event handlers, forms, frames and objects go, CSS is filtered, and every URL must pass the rules above
    /// (links: <see cref="MayOpenLink"/> or an in-page <c>#anchor</c>; anything else, images and CSS <c>url()</c>
    /// included: <see cref="MayLoadImage"/>, or with <paramref name="allowRemoteImages"/> also
    /// <see cref="MayLoadRemoteImage"/>). Then frames are renamed as a second layer: the renderer fetches a
    /// frame's address as soon as it lays one out, before the app is asked.
    /// </summary>
    public static string PrepareForDisplay(string html, bool allowRemoteImages = false, bool dark = false)
    {
        var sanitizer = dark
            ? (allowRemoteImages ? DarkRemoteImagesSanitizer : DarkSanitizer)
            : (allowRemoteImages ? RemoteImagesSanitizer : Sanitizer);
        var cleaned = sanitizer.SanitizeDocument(html);
        cleaned = FrameTagRegex().Replace(cleaned, "<$1badlook-blocked-frame");
        return RgbaColorRegex().Replace(cleaned, ToRendererColor);
    }

    /// <summary>
    /// The sanitizer writes every colour as <c>rgba(r, g, b, alpha)</c> with alpha from 0 to 1, but HtmlRenderer
    /// reads that alpha as 0 to 255, so <c>rgba(37, 99, 235, 1)</c> came out almost invisible. Opaque colours
    /// become <c>#rrggbb</c>; partly transparent ones keep rgba with the alpha the renderer expects.
    /// </summary>
    private static string ToRendererColor(Match match)
    {
        var red = byte.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var green = byte.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var blue = byte.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        var alpha = Math.Clamp(double.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture), 0, 1);

        return alpha switch
        {
            >= 1 => $"#{red:x2}{green:x2}{blue:x2}",
            <= 0 => "transparent",
            _ => string.Create(CultureInfo.InvariantCulture, $"rgba({red}, {green}, {blue}, {(int)Math.Round(alpha * 255)})"),
        };
    }

    // A reply may be saved or sent before a native editor ever loads the draft.
    private static readonly HtmlSanitizer QuoteSanitizer = CreateQuoteSanitizer();

    internal static string PrepareForQuote(string html) => QuoteSanitizer.Sanitize(html);

    private static HtmlSanitizer CreateQuoteSanitizer()
    {
        var sanitizer = new HtmlSanitizer { KeepChildNodes = true };
        sanitizer.AllowedTags.Clear();
        sanitizer.AllowedTags.UnionWith(["div", "p", "br", "span", "strong", "b", "em", "i", "u", "s", "strike",
            "ol", "ul", "li", "blockquote", "a", "pre", "code", "sub", "sup", "hr",
            "h1", "h2", "h3", "h4", "h5", "h6", "table", "thead", "tbody", "tr", "th", "td"]);
        sanitizer.AllowedAttributes.Clear();
        sanitizer.AllowedAttributes.UnionWith(["href", "dir", "colspan", "rowspan"]);
        sanitizer.FilterUrl += (_, e) =>
            e.SanitizedUrl = e.Tag?.TagName == "A" && MayOpenLink(e.OriginalUrl) ? e.OriginalUrl : null;
        return sanitizer;
    }

    private static HtmlSanitizer CreateSanitizer(bool allowRemoteImages, bool dark = false)
    {
        var sanitizer = new HtmlSanitizer();
        // Remove both halves of sender colour schemes together on a dark reading surface.
        if (dark)
        {
            sanitizer.AllowedCssProperties.ExceptWith(["color", "background", "background-color"]);
            sanitizer.AllowedAttributes.ExceptWith(["color", "bgcolor", "text", "link", "vlink"]);
        }

        foreach (var tag in FormTags)
        {
            sanitizer.AllowedTags.Remove(tag);
        }

        // Newsletters lay themselves out with <style> blocks and classes; the CSS in both is filtered
        sanitizer.AllowedTags.Add("style");
        sanitizer.AllowedAttributes.Add("class");

        sanitizer.AllowedSchemes.Clear();
        sanitizer.AllowedSchemes.Add(Uri.UriSchemeHttp);
        sanitizer.AllowedSchemes.Add(Uri.UriSchemeHttps);
        sanitizer.AllowedSchemes.Add(Uri.UriSchemeMailto);

        sanitizer.FilterUrl += (_, e) =>
        {
            var isLink = e.Tag is { TagName: "A" or "AREA" } && e.Tag.GetAttribute("href") == e.OriginalUrl;
            var allowed = isLink
                ? MayOpenLink(e.OriginalUrl) || e.OriginalUrl.StartsWith('#')
                : MayLoadImage(e.OriginalUrl) || (allowRemoteImages && MayLoadRemoteImage(e.OriginalUrl));
            e.SanitizedUrl = allowed ? e.OriginalUrl : null;
        };

        sanitizer.PostProcessDom += (_, e) => WorkAroundRenderer(e.Document, allowRemoteImages);

        return sanitizer;
    }

    /// <summary>
    /// Changes to the cleaned document for HtmlRenderer's sake.
    /// <list type="bullet">
    /// <item>A blocked image (its <c>src</c> removed above) can only draw an empty "broken image" box, and one with a
    /// percentage width becomes as tall as the whole view, so it goes.</item>
    /// <item>The renderer loses every table with a percentage width inside a centred block (<c>&lt;div align="center"&gt;</c>
    /// or <c>text-align: center</c>, as Outlook and Word lay out mail): laid out, but nothing of it painted.
    /// Such tables start their own text alignment, as browsers already do for mail without a doctype (quirks mode);
    /// alignment set inside the table still applies.</item>
    /// </list>
    /// </summary>
    private static void WorkAroundRenderer(AngleSharp.Dom.IDocument document, bool allowRemoteImages)
    {
        foreach (var image in document.QuerySelectorAll("img").ToList())
        {
            var source = image.GetAttribute("src");
            if (!MayLoadImage(source) && !(allowRemoteImages && MayLoadRemoteImage(source)))
                image.Remove();
        }

        foreach (var table in document.QuerySelectorAll("table"))
        {
            if (HasPercentWidth(table))
                table.SetAttribute("style", "text-align: left; " + table.GetAttribute("style"));
        }
    }

    private static bool HasPercentWidth(AngleSharp.Dom.IElement table) =>
        table.GetAttribute("width")?.Trim().EndsWith('%') == true
        || PercentWidthStyleRegex().IsMatch(table.GetAttribute("style") ?? "");

    // width (not min-/max-width) in a style attribute, as the sanitizer writes it
    [GeneratedRegex(@"(?:^|;)\s*width\s*:\s*[\d.]+%", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PercentWidthStyleRegex();

    // The renderer takes a tag's name as everything up to whitespace and lowercases it with the current
    // culture, so match more than that: any casing, and the Turkish dotted İ (İFRAME lowercases to iframe there)
    [GeneratedRegex("<(/?)[iİ]frame", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FrameTagRegex();

    // Before cleaning, so as loose as browsers: any quoting, any case, whitespace before the address
    [GeneratedRegex(@"(<img\b[^>]*?\bsrc\s*=\s*[""']?\s*https?:|url\(\s*[""']?\s*https?:|\bbackground\s*=\s*[""']?\s*https?:)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemoteImageRegex();

    // As the sanitizer writes them: integer channels, decimal alpha
    [GeneratedRegex(@"rgba\(\s*(25[0-5]|2[0-4]\d|1?\d?\d)\s*,\s*(25[0-5]|2[0-4]\d|1?\d?\d)\s*,\s*(25[0-5]|2[0-4]\d|1?\d?\d)\s*,\s*(\d*\.?\d+)\s*\)")]
    private static partial Regex RgbaColorRegex();
}

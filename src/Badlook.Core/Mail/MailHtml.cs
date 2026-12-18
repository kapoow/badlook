using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Badlook.Core.Mail;

/// <summary>
/// HTML mail bodies: converting between HTML and plain text, and moving HTML in and out of the editor.
/// This is not a sanitizer; the editor cleans everything it is given (DOMPurify) before showing it.
/// </summary>
public static partial class MailHtml
{
    /// <summary>
    /// Font of sent mail, so it reads the same everywhere (some programs fall back to a serif font).
    /// The editor uses the same, so what is written is what is sent.
    /// </summary>
    public const string BodyStyle = "font-family: Arial, Helvetica, sans-serif; font-size: 14px;";

    // Marks the wrapper ToDocument adds, so ExtractBody can take it off again
    private const string WrapperAttribute = "data-badlook-body";

    /// <summary>
    /// Plain text as editor HTML: one block per line, like the editor writes it.
    /// </summary>
    public static string FromText(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var html = new StringBuilder();
        foreach (var line in lines)
        {
            html.Append("<div>")
                .Append(line.Length == 0 ? "<br>" : WebUtility.HtmlEncode(line))
                .Append("</div>");
        }

        return html.ToString();
    }

    /// <summary>
    /// The editor's HTML as a complete document for sending, in the standard font.
    /// </summary>
    public static string ToDocument(string bodyHtml)
    {
        return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>" +
               $"<div {WrapperAttribute}=\"\" style=\"{BodyStyle}\">{bodyHtml}</div>" +
               "</body></html>";
    }

    /// <summary>
    /// What goes into the editor from a received or stored HTML mail: the content of its body,
    /// without what only belongs in a document head (styles, scripts) and without inline images
    /// (cid:) that a reply or forward doesn't carry along.
    /// </summary>
    public static string ExtractBody(string html)
    {
        var body = CommentRegex().Replace(html, string.Empty);
        body = HiddenElementsRegex().Replace(body, string.Empty);

        var bodyMatch = BodyRegex().Match(body);
        if (bodyMatch.Success)
        {
            body = bodyMatch.Groups[1].Value;
        }

        body = DocumentTagsRegex().Replace(body, string.Empty);
        body = InlineImageRegex().Replace(body, string.Empty);
        body = body.Trim();

        var wrapper = WrapperRegex().Match(body);
        return wrapper.Success ? wrapper.Groups[1].Value.Trim() : body;
    }

    /// <summary>
    /// HTML as readable plain text: paragraphs and line breaks kept, lists as "- " and "1. ",
    /// quotes as "> ", and link addresses after their text.
    /// </summary>
    public static string ToText(string html)
    {
        var source = CommentRegex().Replace(html, string.Empty);
        source = HiddenElementsRegex().Replace(source, string.Empty);

        var writer = new PlainTextWriter();
        var position = 0;
        foreach (Match tag in TagRegex().Matches(source))
        {
            writer.Text(source[position..tag.Index]);
            position = tag.Index + tag.Length;
            writer.Tag(tag.Groups["close"].Success, tag.Groups["name"].Value.ToLowerInvariant(), tag.Groups["attributes"].Value);
        }

        writer.Text(source[position..]);
        return writer.ToString();
    }

    /// <summary>
    /// Builds plain text line by line, remembering how deeply quoted each line is.
    /// </summary>
    private sealed class PlainTextWriter
    {
        private readonly List<(int Depth, string Text)> _lines = [];
        private readonly StringBuilder _line = new();
        private readonly Stack<ListState> _lists = new();
        private readonly Stack<(string? Href, int Start)> _links = new();
        private readonly StringBuilder _linkText = new();
        private int _quoteDepth;
        private int _lineDepth;
        private int _preDepth;

        public void Text(string raw)
        {
            if (raw.Length == 0)
                return;

            var text = WebUtility.HtmlDecode(raw).Replace(' ', ' ');
            if (_preDepth > 0)
            {
                var lines = text.Replace("\r\n", "\n").Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    if (i > 0)
                    {
                        EndLine(force: true);
                    }

                    Write(lines[i]);
                }

                return;
            }

            text = WhitespaceRegex().Replace(text, " ");
            if (_line.Length == 0)
            {
                text = text.TrimStart();
            }

            Write(text);
        }

        public void Tag(bool isClosing, string name, string attributes)
        {
            switch (name)
            {
                case "br":
                    EndLine(force: true);
                    break;
                case "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    EndParagraph();
                    break;
                case "div" or "tr" or "table" or "section" or "article" or "header" or "footer" or "center" or "hr":
                    EndLine(force: false);
                    break;
                case "td" or "th":
                    if (!isClosing && _line.Length > 0)
                    {
                        Write("\t");
                    }

                    break;
                case "pre":
                    EndLine(force: false);
                    _preDepth = Math.Max(0, _preDepth + (isClosing ? -1 : 1));
                    break;
                case "blockquote":
                    EndLine(force: false);
                    _quoteDepth = Math.Max(0, _quoteDepth + (isClosing ? -1 : 1));
                    break;
                case "ul" or "ol":
                    EndLine(force: false);
                    if (isClosing)
                    {
                        _lists.TryPop(out _);
                        if (_lists.Count == 0)
                        {
                            EndParagraph();
                        }
                    }
                    else
                    {
                        _lists.Push(new ListState(name == "ol"));
                    }

                    break;
                case "li":
                    EndLine(force: false);
                    if (!isClosing)
                    {
                        var list = _lists.TryPeek(out var current) ? current : null;
                        var indent = new string(' ', 2 * Math.Max(0, _lists.Count - 1));
                        Write(list is { IsOrdered: true } ? $"{indent}{++list.Count}. " : $"{indent}- ");
                    }

                    break;
                case "a":
                    if (isClosing)
                    {
                        CloseLink();
                    }
                    else
                    {
                        var href = HrefRegex().Match(attributes) is { Success: true } match
                            ? WebUtility.HtmlDecode(match.Groups["value"].Value).Trim()
                            : null;
                        _links.Push((href, _linkText.Length));
                    }

                    break;
            }
        }

        public override string ToString()
        {
            EndLine(force: false);

            var text = new StringBuilder();
            foreach (var (depth, line) in _lines)
            {
                if (depth > 0)
                {
                    text.Append('>', depth);
                    if (line.Length > 0)
                    {
                        text.Append(' ');
                    }
                }

                text.Append(line).Append('\n');
            }

            return ExtraBlankLinesRegex().Replace(text.ToString(), "\n\n").Trim('\n');
        }

        private void Write(string text)
        {
            if (text.Length == 0)
                return;

            if (_line.Length == 0)
            {
                _lineDepth = _quoteDepth;
            }

            _line.Append(text);
            if (_links.Count > 0)
            {
                _linkText.Append(text);
            }
        }

        private void CloseLink()
        {
            if (!_links.TryPop(out var link))
                return;

            var text = _linkText.ToString(link.Start, _linkText.Length - link.Start).Trim();
            if (_links.Count == 0)
            {
                _linkText.Clear();
            }

            // A link that shows its own address needs nothing added
            if (link.Href is not { Length: > 0 } href ||
                !(href.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ||
                  href.StartsWith("https:", StringComparison.OrdinalIgnoreCase)))
                return;

            if (text.Length > 0 && !SameAddress(text, href))
            {
                Write($" <{href}>");
            }
        }

        private static bool SameAddress(string text, string href)
        {
            static string Bare(string value) => value.Replace("https://", "").Replace("http://", "").TrimEnd('/');
            return string.Equals(Bare(text), Bare(href), StringComparison.OrdinalIgnoreCase);
        }

        /// <param name="force">End the line even when it is empty (an explicit line break).</param>
        private void EndLine(bool force)
        {
            if (_line.Length == 0 && !force)
                return;

            var depth = _line.Length == 0 ? _quoteDepth : _lineDepth;
            _lines.Add((depth, _line.ToString().TrimEnd()));
            _line.Clear();
        }

        private void EndParagraph()
        {
            EndLine(force: false);
            if (_lines.Count > 0 && _lines[^1].Text.Length > 0)
            {
                _lines.Add((_quoteDepth, string.Empty));
            }
        }

        private sealed class ListState(bool isOrdered)
        {
            public bool IsOrdered { get; } = isOrdered;

            public int Count { get; set; }
        }
    }

    // Comments, and declarations such as <!DOCTYPE html>
    [GeneratedRegex("<!--.*?-->|<![^>]*>", RegexOptions.Singleline)]
    private static partial Regex CommentRegex();

    [GeneratedRegex(@"<(head|style|script|title)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HiddenElementsRegex();

    [GeneratedRegex(@"<body\b[^>]*>(.*?)(</body\s*>|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BodyRegex();

    [GeneratedRegex(@"</?(html|body|head|meta|link|base)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex DocumentTagsRegex();

    [GeneratedRegex(@"<img\b[^>]*\bsrc\s*=\s*[""']?\s*cid:[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex InlineImageRegex();

    [GeneratedRegex(@"^<div\s+data-badlook-body\b[^>]*>(.*)</div>$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex WrapperRegex();

    [GeneratedRegex(@"<(?<close>/)?(?<name>[a-zA-Z][a-zA-Z0-9]*)(?<attributes>[^>]*)>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\bhref\s*=\s*(?:""(?<value>[^""]*)""|'(?<value>[^']*)'|(?<value>[^\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex HrefRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExtraBlankLinesRegex();
}

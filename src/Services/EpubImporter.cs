using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace MemoPadCm6.Services;

/// <summary>从电子书里抽出的纯文本：书名 + 正文（已统一 LF）。</summary>
public sealed record EbookImport(string Title, string Text);

/// <summary>
/// EPUB 导入：EPUB 本质是 ZIP + OPF 目录 + 若干 XHTML 章节。
/// 不引第三方解包/HTML 库，用内置 ZipArchive 和 System.Xml 解析。
/// </summary>
public static class EpubImporter
{
    private static readonly XNamespace Opf = "http://www.idpf.org/2007/opf";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Container = "urn:oasis:names:tc:opendocument:xmlns:container";

    public static EbookImport Import(string path)
    {
        using var zip = ZipFile.OpenRead(path);

        var opfEntry = FindOpfEntry(zip);
        string title = Path.GetFileNameWithoutExtension(path);
        var chapterHrefs = new List<string>();

        if (opfEntry is not null)
        {
            var opfDir = Path.GetDirectoryName(opfEntry.FullName)?.Replace('\\', '/') ?? "";
            using var opfStream = opfEntry.Open();
            var opf = XDocument.Load(opfStream);

            title = opf.Descendants(Dc + "title").FirstOrDefault()?.Value.Trim() ?? title;

            // manifest: id -> href
            var manifest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in opf.Descendants(Opf + "item"))
            {
                var id = (string?)item.Attribute("id");
                var href = (string?)item.Attribute("href");
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(href)) manifest[id] = href;
            }

            // spine 顺序就是阅读顺序
            foreach (var re in opf.Descendants(Opf + "itemref"))
            {
                var idref = (string?)re.Attribute("idref");
                if (idref is not null && manifest.TryGetValue(idref, out var href))
                    chapterHrefs.Add(NormalizeHref(opfDir, href));
            }
        }

        // 兜底：OPF 解析失败时，按文件名顺序捡所有 xhtml/html
        if (chapterHrefs.Count == 0)
        {
            chapterHrefs = zip.Entries
                .Where(e => e.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase)
                         || e.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                         || e.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.FullName)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var sb = new StringBuilder();
        foreach (var href in chapterHrefs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var entry = zip.GetEntry(href) ?? zip.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, href, StringComparison.OrdinalIgnoreCase));
            if (entry is null) continue;

            string chapter;
            try
            {
                using var s = entry.Open();
                chapter = XHtmlToText(s);
            }
            catch
            {
                chapter = RegexStripTags(ReadEntryText(entry));
            }

            if (!string.IsNullOrWhiteSpace(chapter))
            {
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(chapter.Trim());
            }
        }

        return new EbookImport(title, NormalizeLf(sb.ToString()));
    }

    private static ZipArchiveEntry? FindOpfEntry(ZipArchive zip)
    {
        var container = zip.GetEntry("META-INF/container.xml");
        if (container is not null)
        {
            try
            {
                using var s = container.Open();
                var doc = XDocument.Load(s);
                var root = doc.Descendants(Container + "rootfile").FirstOrDefault();
                var full = (string?)root?.Attribute("full-path");
                if (!string.IsNullOrEmpty(full))
                {
                    var entry = zip.GetEntry(full);
                    if (entry is not null) return entry;
                }
            }
            catch { /* 落到下面按扩展名找 */ }
        }

        return zip.Entries.FirstOrDefault(e =>
            e.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeHref(string opfDir, string href)
    {
        href = Uri.UnescapeDataString(href);
        if (string.IsNullOrEmpty(opfDir)) return href;
        return $"{opfDir.TrimEnd('/')}/{href}";
    }

    private static string ReadEntryText(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var sr = new StreamReader(s, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    // ---------------- XHTML -> 纯文本 ----------------

    private static string XHtmlToText(Stream stream)
    {
        using var sr = new StreamReader(stream, Encoding.UTF8);
        var raw = sr.ReadToEnd();
        var pre = PreDecodeHtmlEntities(raw);
        var doc = XDocument.Parse(pre);
        var body = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "body") ?? doc.Root;
        var sb = new StringBuilder();
        if (body is not null) Walk(body, sb);
        return RegexStripTags(sb.ToString());
    }

    /// <summary>
    /// XHTML 里常带 XML 不认识的 HTML 命名实体（&amp;nbsp; 等），直接 Parse 会抛 XmlException。
    /// 先保护 XML 自带实体，用 WebUtility 解码其余 HTML 实体，再还原保护位。
    /// </summary>
    private static string PreDecodeHtmlEntities(string html)
    {
        const string amp = "\u0001", lt = "\u0002", gt = "\u0003", quot = "\u0004", apos = "\u0005";
        html = html.Replace("&amp;", amp).Replace("&lt;", lt).Replace("&gt;", gt)
                    .Replace("&quot;", quot).Replace("&apos;", apos);
        html = System.Net.WebUtility.HtmlDecode(html);
        return html.Replace(amp, "&amp;").Replace(lt, "&lt;").Replace(gt, "&gt;")
                    .Replace(quot, "&quot;").Replace(apos, "&apos;");
    }

    private static void Walk(XElement el, StringBuilder sb)
    {
        var local = el.Name.LocalName.ToLowerInvariant();

        // 这些内容不进正文
        if (local == "script" || local == "style" || local == "head"
            || local == "noscript" || local == "title") return;

        if (local == "img")
        {
            var alt = (string?)el.Attribute("alt");
            sb.Append(string.IsNullOrWhiteSpace(alt) ? "[图片]" : $"[图片:{alt.Trim()}]");
            return;
        }

        var block = local == "p" || local == "div" || local == "section" || local == "article"
            || local == "blockquote" || local == "li" || local == "tr"
            || local == "h1" || local == "h2" || local == "h3" || local == "h4" || local == "h5" || local == "h6" || local == "pre";

        if (block && sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');

        if (local.StartsWith("h", StringComparison.Ordinal) && local.Length == 2
            && int.TryParse(local[1..], out var hl) && hl is >= 1 and <= 6)
        {
            sb.Append(new string('#', hl)).Append(' ');
        }

        foreach (var node in el.Nodes())
        {
            if (node is XText text) sb.Append(Collapse(text.Value));
            else if (node is XElement child) Walk(child, sb);
            else if (node is XCData cdata) sb.Append(Collapse(cdata.Value));
        }

        if (block)
        {
            if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
        }
    }

    private static string Collapse(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        var lastSpace = false;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace) { sb.Append(' '); lastSpace = true; }
            }
            else
            {
                sb.Append(c);
                lastSpace = false;
            }
        }
        return sb.ToString().Replace('\u00A0', ' ');
    }

    private static string RegexStripTags(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var noTags = System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", "");
        var decoded = System.Net.WebUtility.HtmlDecode(noTags);
        return NormalizeLf(decoded);
    }

    private static string NormalizeLf(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n');
}

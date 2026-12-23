using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HtmlAgilityPack;

namespace FileConverter.Infrastructure.Documents;

/// <summary>EPUB reading and writing, and FB2 reading, with HTML as the common form.</summary>
public static class Ebooks
{
    public static string ReadEpub(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entries = zip.Entries.GroupBy(e => e.FullName).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        XDocument Load(string name)
        {
            if (!entries.TryGetValue(name, out var entry)) throw new InvalidDataException("This is not a valid EPUB file.");
            using var s = entry.Open();
            return XDocument.Load(s);
        }

        if (entries.ContainsKey("META-INF/encryption.xml") && entries.ContainsKey("META-INF/rights.xml"))
            throw new InvalidDataException("This e-book is copy-protected and cannot be converted.");

        var opfPath = Load("META-INF/container.xml").Descendants().First(e => e.Name.LocalName == "rootfile").Attribute("full-path")!.Value;
        var opf = Load(opfPath);
        var manifest = opf.Descendants().Where(e => e.Name.LocalName == "item" && e.Attribute("id") != null)
            .GroupBy(e => e.Attribute("id")!.Value).ToDictionary(g => g.Key, g => g.First());

        var body = new StringBuilder();
        foreach (var itemRef in opf.Descendants().Where(e => e.Name.LocalName == "itemref"))
        {
            if (!manifest.TryGetValue(itemRef.Attribute("idref")?.Value ?? "", out var item)) continue;
            if ((item.Attribute("properties")?.Value ?? "").Split(' ').Contains("nav")) continue;
            var chapterPath = Resolve(opfPath, item.Attribute("href")!.Value);
            if (!entries.TryGetValue(chapterPath, out var chapter)) continue;

            var html = new HtmlDocument();
            using (var s = chapter.Open()) html.Load(s, Encoding.UTF8);
            foreach (var img in html.DocumentNode.Descendants("img").ToList())
            {
                if (entries.TryGetValue(Resolve(chapterPath, img.GetAttributeValue("src", "")), out var image))
                {
                    using var s = image.Open();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    img.SetAttributeValue("src", ToDataUri(image.Name, ms.ToArray()));
                }
            }
            body.Append((html.DocumentNode.SelectSingleNode("//body") ?? html.DocumentNode).InnerHtml).Append('\n');
        }
        if (body.Length == 0) throw new InvalidDataException("No readable chapters were found in this EPUB.");
        return body.ToString();
    }

    private static string Resolve(string from, string href)
    {
        if (href.Length == 0 || href.Contains("://") || href.StartsWith("data:")) return "";
        return Uri.UnescapeDataString(new Uri(new Uri("http://x/" + from), href.Split('#')[0]).AbsolutePath.TrimStart('/'));
    }

    public static string ToDataUri(string fileName, byte[] bytes)
    {
        var mime = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".svg" => "image/svg+xml",
            ".webp" => "image/webp", ".bmp" => "image/bmp", _ => "image/png"
        };
        return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
    }

    public static string ReadFb2(string path)
    {
        var doc = XDocument.Load(path);
        var images = doc.Descendants().Where(e => e.Name.LocalName == "binary" && e.Attribute("id") != null)
            .GroupBy(e => e.Attribute("id")!.Value)
            .ToDictionary(g => g.Key, g => $"data:{g.First().Attribute("content-type")?.Value ?? "image/jpeg"};base64,{Regex.Replace(g.First().Value, @"\s", "")}");

        string Render(XNode node, int level)
        {
            if (node is XText t) return WebUtility.HtmlEncode(t.Value);
            if (node is not XElement e) return "";
            string Inner(int l) => string.Concat(e.Nodes().Select(n => Render(n, l)));
            switch (e.Name.LocalName)
            {
                case "section": return Inner(level + 1);
                case "title": return $"<h{Math.Clamp(level, 1, 6)}>{string.Join(" ", e.Elements().Select(p => WebUtility.HtmlEncode(p.Value)))}</h{Math.Clamp(level, 1, 6)}>\n";
                case "subtitle": return $"<h{Math.Clamp(level + 1, 1, 6)}>{Inner(level)}</h{Math.Clamp(level + 1, 1, 6)}>\n";
                case "p" or "v" or "text-author": return $"<p>{Inner(level)}</p>\n";
                case "strong": return $"<b>{Inner(level)}</b>";
                case "emphasis": return $"<i>{Inner(level)}</i>";
                case "epigraph" or "cite" or "poem": return $"<blockquote>{Inner(level)}</blockquote>\n";
                case "empty-line": return "<br>";
                case "table" or "tr" or "td" or "th": return $"<{e.Name.LocalName}>{Inner(level)}</{e.Name.LocalName}>";
                case "image":
                    var id = e.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value.TrimStart('#') ?? "";
                    return images.TryGetValue(id, out var src) ? $"<img src=\"{src}\">" : "";
                default: return Inner(level);
            }
        }

        return string.Concat(doc.Root!.Elements().Where(e => e.Name.LocalName == "body").Select(b => Render(b, 1)));
    }

    public static void WriteEpub(HtmlDocument source, string title, string path)
    {
        var html = new HtmlDocument { OptionOutputAsXml = true, OptionWriteEmptyNodes = true };
        html.LoadHtml((source.DocumentNode.SelectSingleNode("//body") ?? source.DocumentNode).InnerHtml);
        foreach (var node in html.DocumentNode.Descendants().Where(n => n.Name is "script" or "style" or "#comment").ToList()) node.Remove();

        var images = new List<(string Name, string Mime, byte[] Data)>();
        foreach (var img in html.DocumentNode.Descendants("img").ToList())
        {
            var match = Regex.Match(img.GetAttributeValue("src", ""), @"^data:(image/([\w+]+));base64,(.+)$", RegexOptions.Singleline);
            if (!match.Success) { img.Remove(); continue; } // e-book readers do not load remote pictures
            var ext = match.Groups[2].Value switch { "jpeg" => "jpg", "svg+xml" => "svg", var other => other };
            var name = $"images/image{images.Count + 1}.{ext}";
            images.Add((name, match.Groups[1].Value, Convert.FromBase64String(match.Groups[3].Value)));
            img.SetAttributeValue("src", name);
            if (img.GetAttributeValue("alt", null!) == null) img.SetAttributeValue("alt", "");
        }

        // One chapter per top-level heading.
        var chapters = new List<(string Title, StringBuilder Body)> { (title, new StringBuilder()) };
        var roots = html.DocumentNode.ChildNodes.ToList();
        while (roots.Count(n => n.Name != "#text" || n.InnerText.Trim().Length > 0) == 1
               && roots.Single(n => n.Name != "#text" || n.InnerText.Trim().Length > 0) is { Name: "div" or "article" or "main" or "section" } only)
        {
            roots = only.ChildNodes.ToList();
        }
        foreach (var node in roots)
        {
            if (node.Name == "h1")
            {
                var heading = HtmlEntity.DeEntitize(node.InnerText).Trim();
                if (chapters[^1].Body.ToString().Trim().Length == 0) chapters.RemoveAt(chapters.Count - 1);
                chapters.Add((heading.Length > 0 ? heading : title, new StringBuilder()));
            }
            chapters[^1].Body.Append(ToXhtml(node));
        }

        static string X(string s) => WebUtility.HtmlEncode(s);
        using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        void Add(string name, string text, CompressionLevel level = CompressionLevel.Optimal)
        {
            using var w = new StreamWriter(zip.CreateEntry(name, level).Open(), new UTF8Encoding(false));
            w.Write(text);
        }
        string Xhtml(string heading, string body) =>
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!DOCTYPE html>\n<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:epub=\"http://www.idpf.org/2007/ops\"><head><title>" +
            X(heading) + "</title><style>table{border-collapse:collapse}td,th{border:1px solid #999;padding:4px}img{max-width:100%}pre{white-space:pre-wrap}</style></head><body>" + body + "</body></html>";

        Add("mimetype", "application/epub+zip", CompressionLevel.NoCompression);
        Add("META-INF/container.xml", "<?xml version=\"1.0\"?><container version=\"1.0\" xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\"><rootfiles><rootfile full-path=\"content.opf\" media-type=\"application/oebps-package+xml\"/></rootfiles></container>");
        for (int i = 0; i < chapters.Count; i++) Add($"chapter{i + 1}.xhtml", Xhtml(chapters[i].Title, chapters[i].Body.ToString()));
        Add("nav.xhtml", Xhtml("Contents", "<nav epub:type=\"toc\"><ol>" + string.Concat(chapters.Select((c, i) => $"<li><a href=\"chapter{i + 1}.xhtml\">{X(c.Title)}</a></li>")) + "</ol></nav>"));
        foreach (var image in images)
        {
            using var s = zip.CreateEntry(image.Name).Open();
            s.Write(image.Data);
        }
        Add("content.opf",
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><package xmlns=\"http://www.idpf.org/2007/opf\" version=\"3.0\" unique-identifier=\"id\"><metadata xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:identifier id=\"id\">urn:uuid:{Guid.NewGuid()}</dc:identifier><dc:title>{X(title)}</dc:title><dc:language>und</dc:language><meta property=\"dcterms:modified\">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</meta></metadata><manifest><item id=\"nav\" href=\"nav.xhtml\" media-type=\"application/xhtml+xml\" properties=\"nav\"/>" +
            string.Concat(chapters.Select((_, i) => $"<item id=\"c{i + 1}\" href=\"chapter{i + 1}.xhtml\" media-type=\"application/xhtml+xml\"/>")) +
            string.Concat(images.Select((im, i) => $"<item id=\"i{i + 1}\" href=\"{im.Name}\" media-type=\"{im.Mime}\"/>")) +
            "</manifest><spine>" + string.Concat(chapters.Select((_, i) => $"<itemref idref=\"c{i + 1}\"/>")) + "</spine></package>");
    }

    /// <summary>EPUB content must be well-formed XML, which ordinary HTML is not.</summary>
    private static string ToXhtml(HtmlNode node)
    {
        if (node.NodeType == HtmlNodeType.Text) return WebUtility.HtmlEncode(HtmlEntity.DeEntitize(node.InnerText));
        if (node.NodeType != HtmlNodeType.Element) return "";
        var children = string.Concat(node.ChildNodes.Select(ToXhtml));
        if (!Regex.IsMatch(node.Name, "^[a-z][a-z0-9]*$")) return children;
        var attributes = string.Concat(node.Attributes
            .Where(a => a.Name is "href" or "src" or "alt" or "id" or "colspan" or "rowspan" or "title" or "start")
            .GroupBy(a => a.Name)
            .Select(g => $" {g.Key}=\"{WebUtility.HtmlEncode(HtmlEntity.DeEntitize(g.First().Value))}\""));
        return children.Length == 0 && node.Name is "br" or "hr" or "img" or "col" or "wbr"
            ? $"<{node.Name}{attributes}/>"
            : $"<{node.Name}{attributes}>{children}</{node.Name}>";
    }
}

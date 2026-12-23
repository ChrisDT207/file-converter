using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using FileConverter.Infrastructure.Documents;
using HtmlAgilityPack;
using HtmlToOpenXml;
using Markdig;

namespace FileConverter.Infrastructure.Converters;

/// <summary>
/// Built-in document engine. Every source is read into HTML and written out from there, so headings, emphasis, lists,
/// tables, links and pictures carry over between all of these formats.
/// </summary>
public class DocumentConverter : IFileConverter
{
    private static readonly HashSet<string> Sources = new() { "docx", "docm", "md", "txt", "log", "html", "htm", "xhtml", "epub", "fb2", "rtf" };
    private static readonly HashSet<string> Targets = new() { "html", "txt", "md", "docx", "rtf", "epub", "tex", "xlsx", "csv", "pdf" };

    private readonly BrowserPdfRenderer _pdfRenderer;

    public DocumentConverter(BrowserPdfRenderer pdfRenderer)
    {
        _pdfRenderer = pdfRenderer;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public string Name => "Built-in document engine";
    public int Priority => 60;
    public bool IsAvailable() => true;

    public bool CanConvert(string sourceExtension, string targetExtension)
    {
        if (sourceExtension == targetExtension || !Sources.Contains(sourceExtension) || !Targets.Contains(targetExtension)) return false;
        if (targetExtension == "pdf") return _pdfRenderer.IsAvailable;
        if (targetExtension is "xlsx" or "csv") return sourceExtension is "docx" or "docm" or "md" or "html" or "htm" or "xhtml" or "rtf";
        return !(sourceExtension is "htm" && targetExtension is "html");
    }

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var source = FormatPath.GetExtension(sourcePath);
        var baseName = FormatPath.GetBaseName(sourcePath);
        var output = Path.Combine(outputDir, $"{baseName}.{targetExtension}");
        bool isWebPage = source is "html" or "htm" or "xhtml";
        bool isPlain = source is "txt" or "log";

        if (isWebPage && targetExtension == "pdf")
        {
            await _pdfRenderer.RenderAsync(sourcePath, output, ct); // straight from the original, with its own styling
            return new[] { output };
        }

        if (isPlain && targetExtension is "txt" or "md" or "docx")
        {
            var text = TextFile.NormalizeNewLines(TextFile.Read(sourcePath));
            if (targetExtension == "docx") WritePlainDocx(text, output);
            else if (targetExtension == "md" && source == "log") await File.WriteAllTextAsync(output, $"```\n{text.TrimEnd()}\n```\n", ct);
            else await File.WriteAllTextAsync(output, text, ct);
            return new[] { output };
        }

        var html = await ReadAsHtmlAsync(sourcePath, source, baseName, ct);

        switch (targetExtension)
        {
            case "html":
                await File.WriteAllTextAsync(output, html, new UTF8Encoding(false), ct);
                return new[] { output };

            case "pdf":
                var page = Path.Combine(Path.GetTempPath(), "FileConverter", Guid.NewGuid().ToString("N") + ".html");
                Directory.CreateDirectory(Path.GetDirectoryName(page)!);
                await File.WriteAllTextAsync(page, html, new UTF8Encoding(false), ct);
                try { await _pdfRenderer.RenderAsync(page, output, ct); }
                finally { File.Delete(page); }
                return new[] { output };
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        if (isWebPage) InlineLocalImages(doc, Path.GetDirectoryName(Path.GetFullPath(sourcePath))!);
        var body = doc.DocumentNode.SelectSingleNode("//body") ?? doc.DocumentNode;

        switch (targetExtension)
        {
            case "txt":
                await File.WriteAllTextAsync(output, HtmlText.ToPlainText(body), ct);
                break;
            case "rtf":
                await File.WriteAllTextAsync(output, HtmlText.ToRtf(body), Encoding.ASCII, ct);
                break;
            case "tex":
                await File.WriteAllTextAsync(output, HtmlText.ToLatex(body, baseName), ct);
                break;
            case "epub":
                Ebooks.WriteEpub(doc, baseName, output);
                break;
            case "md":
                foreach (var node in body.Descendants().Where(n => n.Name is "script" or "style" or "#comment").ToList()) node.Remove();
                var converter = new ReverseMarkdown.Converter(new ReverseMarkdown.Config
                {
                    GithubFlavored = true
                });
                await File.WriteAllTextAsync(output, converter.Convert(body.InnerHtml).Trim() + "\n", ct);
                break;
            case "docx":
                await WriteDocxAsync(body.InnerHtml, output, ct);
                break;
            case "xlsx" or "csv":
                var tables = HtmlText.ReadTables(doc);
                if (tables.Count == 0) throw new InvalidDataException("No tables were found in this document, so there is nothing to put in a spreadsheet.");
                var book = new DataBook(tables.Select((t, i) => DataTableSheet.FromRows($"Table {i + 1}", t)).ToList());
                return targetExtension == "xlsx" ? DataWriters.WriteXlsx(book, output) : DataWriters.WriteDelimited(book, output, ',');
        }
        return new[] { output };
    }

    private static async Task<string> ReadAsHtmlAsync(string path, string source, string title, CancellationToken ct)
    {
        switch (source)
        {
            case "html" or "htm" or "xhtml":
                return TextFile.Read(path);

            case "md":
                var pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();
                var rendered = new HtmlDocument();
                rendered.LoadHtml(Markdown.ToHtml(TextFile.Read(path), pipeline));
                InlineLocalImages(rendered, Path.GetDirectoryName(Path.GetFullPath(path))!);
                return HtmlTemplate.Page(title, rendered.DocumentNode.OuterHtml);

            case "docx" or "docm":
                // Shared access, so a document that is still open in Word can be converted.
                await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    return HtmlTemplate.Page(title, new Mammoth.DocumentConverter().ConvertToHtml(stream).Value);
                }

            case "rtf":
                var rtf = RtfPipe.Rtf.ToHtml(await File.ReadAllTextAsync(path, Encoding.GetEncoding(1252), ct));
                // Word stores a second copy of each picture as a Windows metafile, which nothing but old Windows programs can show.
                return HtmlTemplate.Page(title, Regex.Replace(rtf, "<img[^>]*src=\"data:windows/metafile[^>]*>", string.Empty));

            case "epub":
                return HtmlTemplate.Page(title, Ebooks.ReadEpub(path));

            case "fb2":
                return HtmlTemplate.Page(title, Ebooks.ReadFb2(path));

            default:
                return HtmlTemplate.Page(title, $"<pre>{WebUtility.HtmlEncode(TextFile.Read(path))}</pre>");
        }
    }

    private static void InlineLocalImages(HtmlDocument doc, string baseDirectory)
    {
        foreach (var img in doc.DocumentNode.Descendants("img").ToList())
        {
            var src = HtmlEntity.DeEntitize(img.GetAttributeValue("src", ""));
            if (src.Length == 0 || src.Contains(':') || src.StartsWith("//")) continue;
            var file = Path.GetFullPath(Path.Combine(baseDirectory, Uri.UnescapeDataString(src.Split('?', '#')[0]).TrimStart('/', '\\')));
            if (File.Exists(file)) img.SetAttributeValue("src", Ebooks.ToDataUri(file, File.ReadAllBytes(file)));
        }
    }

    internal static async Task WriteDocxAsync(string html, string output, CancellationToken ct)
    {
        using var word = WordprocessingDocument.Create(output, WordprocessingDocumentType.Document);
        var main = word.AddMainDocumentPart();
        main.Document = new Document(new Body());
        var converter = new HtmlConverter(main);
        converter.HtmlStyles.DefaultStyles.TableStyle = "TableGrid";
        await converter.ParseBody(html, ct);
        AppendPageSettings(main.Document.Body!);
        main.Document.Save();
    }

    private static void WritePlainDocx(string text, string output)
    {
        using var word = WordprocessingDocument.Create(output, WordprocessingDocumentType.Document);
        var body = new Body();
        foreach (var line in text.TrimEnd('\n').Split('\n'))
        {
            var run = new Run();
            var parts = line.Split('\t');
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) run.Append(new TabChar());
                var clean = new string(parts[i].Where(System.Xml.XmlConvert.IsXmlChar).ToArray());
                run.Append(new Text(clean) { Space = SpaceProcessingModeValues.Preserve });
            }
            body.Append(new Paragraph(new ParagraphProperties(new SpacingBetweenLines { After = "0" }), run));
        }
        AppendPageSettings(body);
        word.AddMainDocumentPart().Document = new Document(body);
    }

    private static void AppendPageSettings(Body body)
    {
        if (body.Elements<SectionProperties>().Any()) return;
        body.Append(new SectionProperties(
            new PageSize { Width = 11906, Height = 16838 },
            new PageMargin { Top = 1134, Bottom = 1134, Left = 1134, Right = 1134, Header = 708, Footer = 708, Gutter = 0 }));
    }
}

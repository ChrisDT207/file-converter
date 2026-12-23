using System.Net;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using FileConverter.Infrastructure.Documents;
using HtmlAgilityPack;
using D = DocumentFormat.OpenXml.Drawing;

namespace FileConverter.Infrastructure.Converters;

/// <summary>The words of a presentation (titles, bullets, tables, notes) as a text outline.</summary>
public class PresentationTextConverter : IFileConverter
{
    public string Name => "Built-in presentation text extraction";
    public virtual int Priority => 60;
    public virtual bool IsAvailable() => true;
    public virtual bool CanConvert(string sourceExtension, string targetExtension) =>
        (sourceExtension is "pptx" or "pptm") && (targetExtension is "txt" or "md" or "docx");

    public virtual async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var output = Path.Combine(outputDir, $"{FormatPath.GetBaseName(sourcePath)}.{targetExtension}");
        var html = string.Concat(ReadSlides(sourcePath));

        if (targetExtension == "docx")
        {
            await DocumentConverter.WriteDocxAsync(html, output, ct);
            return new[] { output };
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        await File.WriteAllTextAsync(output, targetExtension == "txt"
            ? HtmlText.ToPlainText(doc.DocumentNode)
            : new ReverseMarkdown.Converter(new ReverseMarkdown.Config { GithubFlavored = true }).Convert(html).Trim() + "\n", ct);
        return new[] { output };
    }

    protected static List<string> ReadSlides(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var deck = PresentationDocument.Open(stream, false);
        var main = deck.PresentationPart ?? throw new InvalidDataException("This is not a valid presentation.");
        var slides = new List<string>();

        foreach (var id in main.Presentation?.SlideIdList?.Elements<SlideId>() ?? Enumerable.Empty<SlideId>())
        {
            if (id.RelationshipId?.Value is not { } rel || main.GetPartById(rel) is not SlidePart { Slide: { } slide } part) continue;

            string? title = null;
            var body = new StringBuilder();
            foreach (var element in slide.CommonSlideData?.ShapeTree?.Descendants() ?? Enumerable.Empty<OpenXmlElement>())
            {
                if (element is Shape { TextBody: { } text } shape)
                {
                    var type = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value;
                    if (type == PlaceholderValues.SlideNumber || type == PlaceholderValues.Footer || type == PlaceholderValues.DateAndTime) continue;
                    if (title == null && (type == PlaceholderValues.Title || type == PlaceholderValues.CenteredTitle))
                        title = string.Join(" ", text.Elements<D.Paragraph>().Select(TextOf)).Trim();
                    else body.Append(Bullets(text.Elements<D.Paragraph>()));
                }
                else if (element is D.Table table)
                {
                    body.Append("<table>");
                    bool first = true;
                    foreach (var row in table.Elements<D.TableRow>())
                    {
                        var tag = first ? "th" : "td";
                        first = false;
                        body.Append("<tr>");
                        foreach (var cell in row.Elements<D.TableCell>())
                            body.Append($"<{tag}>").Append(WebUtility.HtmlEncode(string.Join(" ", cell.Descendants<D.Paragraph>().Select(TextOf)))).Append($"</{tag}>");
                        body.Append("</tr>");
                    }
                    body.Append("</table>\n");
                }
            }

            var notes = part.NotesSlidePart?.NotesSlide?.Descendants<Shape>()
                .Where(s => s.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value == PlaceholderValues.Body)
                .SelectMany(s => s.TextBody?.Elements<D.Paragraph>().Select(TextOf) ?? Enumerable.Empty<string>())
                .Where(t => t.Trim().Length > 0).ToList();
            if (notes is { Count: > 0 }) body.Append("<p><em>Notes: ").Append(WebUtility.HtmlEncode(string.Join(" ", notes))).Append("</em></p>\n");

            var heading = string.IsNullOrWhiteSpace(title) ? $"Slide {slides.Count + 1}" : title;
            slides.Add($"<h2>{WebUtility.HtmlEncode(heading)}</h2>\n{body}");
        }

        if (slides.Count == 0) throw new InvalidDataException("This presentation has no slides.");
        return slides;
    }

    private static string TextOf(D.Paragraph paragraph) =>
        string.Concat(paragraph.Descendants().Select(e => e is D.Text t ? t.Text : e is D.Break ? " " : ""));

    private static string Bullets(IEnumerable<D.Paragraph> paragraphs)
    {
        var sb = new StringBuilder();
        int depth = -1;
        foreach (var p in paragraphs)
        {
            var text = TextOf(p).Trim();
            if (text.Length == 0) continue;
            int level = Math.Min(p.ParagraphProperties?.Level?.Value ?? 0, depth + 1);
            if (level > depth) { sb.Append("<ul>"); depth = level; }
            else
            {
                sb.Append("</li>");
                for (; depth > level; depth--) sb.Append("</ul></li>");
            }
            sb.Append("<li>").Append(WebUtility.HtmlEncode(text));
        }
        for (; depth >= 0; depth--) sb.Append("</li></ul>");
        return sb.Append('\n').ToString();
    }
}

/// <summary>Simple text-only slides, for computers without PowerPoint or LibreOffice.</summary>
public class PresentationFallbackConverter : PresentationTextConverter
{
    private readonly BrowserPdfRenderer _pdfRenderer;

    public PresentationFallbackConverter(BrowserPdfRenderer pdfRenderer) => _pdfRenderer = pdfRenderer;

    public override int Priority => 40;
    public override bool CanConvert(string sourceExtension, string targetExtension) =>
        (sourceExtension is "pptx" or "pptm") && (targetExtension == "html" || (targetExtension == "pdf" && _pdfRenderer.IsAvailable));

    public override async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var baseName = FormatPath.GetBaseName(sourcePath);
        var output = Path.Combine(outputDir, $"{baseName}.{targetExtension}");
        var html = HtmlTemplate.Page(baseName, string.Concat(ReadSlides(sourcePath).Select(s => $"<section>{s}</section>")),
            "section{border:1px solid #cbd5e1;border-radius:8px;padding:24px 32px;margin-bottom:24px;font-size:14pt}@page{size:A4 landscape}@media print{section{border:0;break-after:page}section:last-child{break-after:auto}}");

        if (targetExtension == "html")
        {
            await File.WriteAllTextAsync(output, html, ct);
            return new[] { output };
        }

        var page = Path.Combine(Path.GetTempPath(), "FileConverter", Guid.NewGuid().ToString("N") + ".html");
        Directory.CreateDirectory(Path.GetDirectoryName(page)!);
        await File.WriteAllTextAsync(page, html, ct);
        try { await _pdfRenderer.RenderAsync(page, output, ct); }
        finally { File.Delete(page); }
        return new[] { output };
    }
}

using System.Text;
using System.Text.RegularExpressions;
using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using FileConverter.Infrastructure.Documents;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace FileConverter.Infrastructure.Converters;

/// <summary>PDF pages to pictures, slides and text. Scanned pages are read with the text recognition built into Windows.</summary>
public class PdfConverter : IFileConverter
{
    private const double Dpi = 200;

    public string Name => "Built-in PDF engine";
    public int Priority => 60;
    public bool IsAvailable() => true;
    public bool CanConvert(string sourceExtension, string targetExtension) =>
        sourceExtension == "pdf" && (targetExtension is "png" or "jpg" or "pptx" or "txt");

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var baseName = FormatPath.GetBaseName(sourcePath);
        var output = Path.Combine(outputDir, $"{baseName}.{targetExtension}");

        if (targetExtension == "txt")
        {
            var pages = await ReadPagesAsync(sourcePath, ct);
            await File.WriteAllTextAsync(output, string.Join("\n\n", pages) + "\n", ct);
            return new[] { output };
        }

        var document = await OpenAsync(sourcePath);
        if (targetExtension == "pptx")
        {
            var slides = new List<byte[]>();
            double width = 0, height = 0;
            for (uint i = 0; i < document.PageCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var page = document.GetPage(i);
                if (i == 0) (width, height) = (page.Size.Width, page.Size.Height);
                slides.Add(await RenderAsync(page, BitmapEncoder.PngEncoderId));
            }
            PptxWriter.WritePictureDeck(slides, width, height, output);
            return new[] { output };
        }

        var outputs = new List<string>();
        var digits = Math.Max(2, document.PageCount.ToString().Length);
        for (uint i = 0; i < document.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var page = document.GetPage(i);
            var name = document.PageCount == 1 ? baseName : $"{baseName}_page_{(i + 1).ToString("D" + digits)}";
            var file = Path.Combine(outputDir, $"{name}.{targetExtension}");
            await File.WriteAllBytesAsync(file, await RenderAsync(page, targetExtension == "jpg" ? BitmapEncoder.JpegEncoderId : BitmapEncoder.PngEncoderId), ct);
            outputs.Add(file);
        }
        return outputs;
    }

    internal static async Task<PdfDocument> OpenAsync(string path)
    {
        try
        {
            return await PdfDocument.LoadFromFileAsync(await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)));
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x8007052B)) // ERROR_WRONG_PASSWORD
        {
            throw new InvalidDataException("This PDF is password-protected. Remove the password and try again.", ex);
        }
    }

    internal static async Task<byte[]> RenderAsync(PdfPage page, Guid encoder)
    {
        var scale = Math.Min(Dpi / 96, 6000 / Math.Max(page.Size.Width, page.Size.Height));
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Round(page.Size.Width * scale),
            DestinationHeight = (uint)Math.Round(page.Size.Height * scale),
            BitmapEncoderId = encoder
        });
        using var ms = new MemoryStream();
        stream.Seek(0);
        await stream.AsStreamForRead().CopyToAsync(ms);
        return ms.ToArray();
    }

    /// <summary>Text of each page with its line breaks.</summary>
    internal static async Task<List<string>> ReadPagesAsync(string path, CancellationToken ct)
    {
        var pages = await Task.Run(() =>
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
            return pdf.GetPages().Select(p =>
            {
                ct.ThrowIfCancellationRequested();
                return Regex.Replace(TextFile.NormalizeNewLines(ContentOrderTextExtractor.GetText(p, true)), @"\n{3,}", "\n\n").Trim();
            }).ToList();
        }, ct);

        if (pages.Any(p => p.Length == 0) && TextRecognizer.IsAvailable)
        {
            var document = await OpenAsync(path);
            for (int i = 0; i < pages.Count; i++)
            {
                if (pages[i].Length > 0) continue;
                ct.ThrowIfCancellationRequested();
                using var page = document.GetPage((uint)i);
                pages[i] = await TextRecognizer.ReadAsync(await RenderAsync(page, BitmapEncoder.PngEncoderId));
            }
        }

        if (pages.All(p => p.Length == 0)) throw new InvalidDataException("No text was found in this PDF.");
        return pages;
    }
}

/// <summary>PDF to editable formats without Word: keeps the text and paragraphs, not the layout.</summary>
public class PdfTextConverter : IFileConverter
{
    public string Name => "Built-in PDF text extraction";
    public int Priority => 40;
    public bool IsAvailable() => true;
    public bool CanConvert(string sourceExtension, string targetExtension) =>
        sourceExtension == "pdf" && (targetExtension is "docx" or "html" or "md" or "rtf");

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var baseName = FormatPath.GetBaseName(sourcePath);
        var output = Path.Combine(outputDir, $"{baseName}.{targetExtension}");
        var paragraphs = (await PdfConverter.ReadPagesAsync(sourcePath, ct))
            .SelectMany(p => p.Split("\n\n"))
            .Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        var html = string.Concat(paragraphs.Select(p => $"<p>{System.Net.WebUtility.HtmlEncode(p).Replace("\n", "<br>")}</p>\n"));

        switch (targetExtension)
        {
            case "docx": await DocumentConverter.WriteDocxAsync(html, output, ct); break;
            case "md": await File.WriteAllTextAsync(output, string.Join("\n\n", paragraphs.Select(p => p.Replace("\n", "  \n"))) + "\n", ct); break;
            case "html": await File.WriteAllTextAsync(output, HtmlTemplate.Page(baseName, html), ct); break;
            case "rtf":
                var doc = new HtmlAgilityPack.HtmlDocument();
                doc.LoadHtml(html);
                await File.WriteAllTextAsync(output, HtmlText.ToRtf(doc.DocumentNode), Encoding.ASCII, ct);
                break;
        }
        return new[] { output };
    }
}

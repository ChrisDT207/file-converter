using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using FileConverter.Infrastructure.Documents;

namespace FileConverter.Infrastructure.Converters;

/// <summary>
/// Spreadsheets and structured data. JSON, YAML and XML convert between each other with their nesting intact; for
/// table formats they are flattened, with nested names joined by dots.
/// </summary>
public class DataConverter : IFileConverter
{
    private static readonly HashSet<string> Sources = new() { "csv", "tsv", "json", "jsonl", "xml", "yaml", "yml", "xlsx", "xlsm", "xlsb", "xls" };
    private static readonly HashSet<string> Targets = new() { "csv", "tsv", "json", "xml", "yaml", "html", "txt", "md", "xlsx", "pdf" };

    private readonly BrowserPdfRenderer _pdfRenderer;

    public DataConverter(BrowserPdfRenderer pdfRenderer) => _pdfRenderer = pdfRenderer;

    public string Name => "Built-in data engine";
    public int Priority => 60;
    public bool IsAvailable() => true;
    public bool CanConvert(string sourceExtension, string targetExtension) =>
        sourceExtension != targetExtension && Sources.Contains(sourceExtension) && Targets.Contains(targetExtension) &&
        (targetExtension != "pdf" || _pdfRenderer.IsAvailable);

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var baseName = FormatPath.GetBaseName(sourcePath);
        var output = Path.Combine(outputDir, $"{baseName}.{targetExtension}");
        var book = await Task.Run(() => DataReaders.Read(sourcePath, FormatPath.GetExtension(sourcePath)), ct);

        switch (targetExtension)
        {
            case "csv": return await Task.Run(() => DataWriters.WriteDelimited(book, output, ','), ct);
            case "tsv": return await Task.Run(() => DataWriters.WriteDelimited(book, output, '\t'), ct);
            case "xlsx": return await Task.Run(() => DataWriters.WriteXlsx(book, output), ct);
            case "json": DataWriters.WriteJson(book, output); break;
            case "xml": DataWriters.WriteXml(book, output); break;
            case "yaml": DataWriters.WriteYaml(book, output); break;
            case "txt": DataWriters.WriteText(book, output); break;
            case "md": DataWriters.WriteMarkdown(book, output); break;
            case "html": await File.WriteAllTextAsync(output, DataWriters.ToHtml(book, baseName), ct); break;
            case "pdf":
                var page = Path.Combine(Path.GetTempPath(), "FileConverter", Guid.NewGuid().ToString("N") + ".html");
                Directory.CreateDirectory(Path.GetDirectoryName(page)!);
                await File.WriteAllTextAsync(page, DataWriters.ToHtml(book, baseName), ct);
                try { await _pdfRenderer.RenderAsync(page, output, ct); }
                finally { File.Delete(page); }
                break;
        }
        return new[] { output };
    }
}

using FileConverter.Core.Interfaces;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

namespace FileConverter.Infrastructure.Services;

public class DocumentSplitService : IDocumentSplitService
{
    private readonly IFileSystemService _fileSystemService;

    public DocumentSplitService(IFileSystemService fileSystemService)
    {
        _fileSystemService = fileSystemService;
    }

    public Task<List<string>> SplitPdfToSinglePagesAsync(string pdfPath, string outputDir, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (!File.Exists(pdfPath))
            {
                throw new FileNotFoundException("PDF file not found", pdfPath);
            }

            _fileSystemService.EnsureDirectoryExists(outputDir);
            var baseName = Path.GetFileNameWithoutExtension(pdfPath);
            var outputFiles = new List<string>();

            using var inputDoc = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import);
            int totalPages = inputDoc.PageCount;

            for (int i = 0; i < totalPages; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var singleDoc = new PdfDocument();
                singleDoc.AddPage(inputDoc.Pages[i]);

                var dest = _fileSystemService.GetUniqueDestinationFilePath(
                    outputDir, 
                    $"{baseName}_page_{i + 1:D3}", 
                    ".pdf"
                );

                singleDoc.Save(dest);
                outputFiles.Add(dest);
            }

            return outputFiles;
        }, ct);
    }

    public Task<List<string>> SplitPdfByRangesAsync(string pdfPath, string outputDir, string rangeExpression, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (!File.Exists(pdfPath))
            {
                throw new FileNotFoundException("PDF file not found", pdfPath);
            }

            _fileSystemService.EnsureDirectoryExists(outputDir);
            var baseName = Path.GetFileNameWithoutExtension(pdfPath);
            var outputFiles = new List<string>();

            using var inputDoc = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import);
            var ranges = ParseRangeExpression(rangeExpression, inputDoc.PageCount);

            int partIndex = 1;
            foreach (var range in ranges)
            {
                ct.ThrowIfCancellationRequested();
                using var partDoc = new PdfDocument();
                for (int page = range.Start; page <= range.End; page++)
                {
                    partDoc.AddPage(inputDoc.Pages[page - 1]);
                }

                var label = range.End > range.Start
                    ? $"{baseName}_part{partIndex}_pages_{range.Start}-{range.End}"
                    : $"{baseName}_part{partIndex}_page_{range.Start}";

                var dest = _fileSystemService.GetUniqueDestinationFilePath(outputDir, label, ".pdf");
                partDoc.Save(dest);
                outputFiles.Add(dest);
                partIndex++;
            }

            return outputFiles;
        }, ct);
    }

    private sealed record PageRange(int Start, int End);

    private static List<PageRange> ParseRangeExpression(string expression, int pageCount)
    {
        var ranges = new List<PageRange>();
        foreach (var token in expression.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = token.Split(new[] { '-', '\u2013' }, StringSplitOptions.TrimEntries);
            var start = 0;
            var end = 0;
            var valid = parts.Length switch
            {
                1 => int.TryParse(parts[0], out start) && (end = start) > 0,
                // "5-" means from page 5 to the end.
                2 => int.TryParse(parts[0], out start) && (parts[1].Length == 0 ? (end = pageCount) > 0 : int.TryParse(parts[1], out end)),
                _ => false
            };
            if (!valid) throw new ArgumentException($"\"{token}\" is not a page range. Use something like 1-3, 5, 7-10.");

            if (start > end) (start, end) = (end, start);
            if (start < 1 || end > pageCount)
            {
                throw new ArgumentException($"\"{token}\" is outside this document, which has {pageCount} page(s).");
            }
            ranges.Add(new PageRange(start, end));
        }

        if (ranges.Count == 0) throw new ArgumentException("Enter at least one page or page range, for example 1-3, 5.");
        return ranges;
    }
}

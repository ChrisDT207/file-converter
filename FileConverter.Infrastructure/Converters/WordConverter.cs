using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using FileConverter.Infrastructure.Office;

namespace FileConverter.Infrastructure.Converters;

public class WordConverter : IFileConverter
{
    private static readonly HashSet<string> Sources = new() { "docx", "doc", "docm", "rtf", "odt", "pdf", "wpd" };

    private static readonly Dictionary<string, int> SaveFormats = new()
    {
        ["pdf"] = 17,
        ["docx"] = 16,
        ["doc"] = 0,
        ["rtf"] = 6,
        ["odt"] = 23
    };

    private readonly WordApp _word;

    public WordConverter(WordApp word) => _word = word;

    public string Name => "Microsoft Word";
    public int Priority => 98;
    public bool IsAvailable() => _word.IsInstalled;
    public bool CanConvert(string sourceExtension, string targetExtension) =>
        sourceExtension != targetExtension && Sources.Contains(sourceExtension) && SaveFormats.ContainsKey(targetExtension);

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var output = Path.GetFullPath(Path.Combine(outputDir, $"{FormatPath.GetBaseName(sourcePath)}.{targetExtension}"));

        var isPdf = FormatPath.GetExtension(sourcePath) == "pdf";
        if (isPdf) EnsureReadablePdf(sourcePath);

        using var stopWatching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watcher = isPdf
            ? Task.Run(() => PdfNoticeResponder.WatchAsync(stopWatching.Token), CancellationToken.None)
            : Task.CompletedTask;

        try
        {
            await _word.RunAsync(app =>
            {
                // A wrong password makes protected files fail straight away instead of waiting on a hidden prompt.
                dynamic doc = app.Documents.Open(
                    FileName: Path.GetFullPath(sourcePath), ConfirmConversions: false, ReadOnly: true, AddToRecentFiles: false,
                    PasswordDocument: "?", Visible: false);
                try { doc.SaveAs2(FileName: output, FileFormat: SaveFormats[targetExtension], AddToRecentFiles: false); }
                finally { doc.Close(0); }
            }, ct);
        }
        finally
        {
            stopWatching.Cancel();
            await watcher;
        }

        return new[] { output };
    }

    /// <summary>Word opens a damaged PDF as plain text and reports success, which would hand the user pages of gibberish.</summary>
    private static void EnsureReadablePdf(string path)
    {
        try
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
            if (pdf.NumberOfPages > 0) return;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException("This PDF is damaged or password-protected.", ex);
        }
        throw new InvalidDataException("This PDF has no pages.");
    }
}

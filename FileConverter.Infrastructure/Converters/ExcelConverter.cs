using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using FileConverter.Infrastructure.Office;

namespace FileConverter.Infrastructure.Converters;

/// <summary>
/// Real workbooks only. Text formats (CSV, JSON...) go through <see cref="DataConverter"/>, because Excel guesses at
/// their contents: it drops leading zeros and rewrites dates using the regional settings.
/// </summary>
public class ExcelConverter : IFileConverter
{
    private static readonly HashSet<string> Sources = new() { "xlsx", "xls", "xlsm", "xlsb", "ods" };

    private static readonly Dictionary<string, int> SaveFormats = new()
    {
        ["pdf"] = 0, ["xlsx"] = 51, ["xls"] = 56, ["ods"] = 60
    };

    private readonly ExcelApp _excel;

    public ExcelConverter(ExcelApp excel) => _excel = excel;

    public string Name => "Microsoft Excel";
    public int Priority => 98;
    public bool IsAvailable() => _excel.IsInstalled;
    public bool CanConvert(string sourceExtension, string targetExtension) =>
        sourceExtension != targetExtension && Sources.Contains(sourceExtension) && SaveFormats.ContainsKey(targetExtension);

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var output = Path.GetFullPath(Path.Combine(outputDir, $"{FormatPath.GetBaseName(sourcePath)}.{targetExtension}"));

        await _excel.RunAsync(app =>
        {
            dynamic book = app.Workbooks.Open(Filename: Path.GetFullPath(sourcePath), UpdateLinks: 0, ReadOnly: true, Password: "?", AddToMru: false);
            try
            {
                if (targetExtension == "pdf") book.ExportAsFixedFormat(0, output);
                else book.SaveAs(output, SaveFormats[targetExtension]);
            }
            finally { book.Close(false); }
        }, ct);

        return new[] { output };
    }
}

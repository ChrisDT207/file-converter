using System.Net;
using System.Text;
using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using FileConverter.Infrastructure.Office;

namespace FileConverter.Infrastructure.Converters;

public class PowerPointConverter : IFileConverter
{
    private const int ImageWidth = 1920;

    private static readonly HashSet<string> Sources = new() { "pptx", "ppt", "pptm", "odp" };

    private static readonly Dictionary<string, int> SaveFormats = new()
    {
        ["pdf"] = 32, ["pptx"] = 24, ["ppt"] = 1, ["odp"] = 35
    };

    private readonly PowerPointApp _powerPoint;

    public PowerPointConverter(PowerPointApp powerPoint) => _powerPoint = powerPoint;

    public string Name => "Microsoft PowerPoint";
    public int Priority => 98;
    public bool IsAvailable() => _powerPoint.IsInstalled;
    public bool CanConvert(string sourceExtension, string targetExtension) =>
        sourceExtension != targetExtension && Sources.Contains(sourceExtension) &&
        (SaveFormats.ContainsKey(targetExtension) || targetExtension is "png" or "jpg" or "html");

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var baseName = FormatPath.GetBaseName(sourcePath);
        var directory = Path.GetFullPath(outputDir);
        var output = Path.Combine(directory, $"{baseName}.{targetExtension}");
        var outputs = new List<string>();

        await _powerPoint.RunAsync(app =>
        {
            dynamic deck = app.Presentations.Open(Path.GetFullPath(sourcePath), -1, 0, 0); // read-only, no window
            try
            {
                if (SaveFormats.TryGetValue(targetExtension, out var format))
                {
                    deck.SaveAs(output, format);
                    outputs.Add(output);
                }
                else if (targetExtension == "html")
                {
                    WriteHtml(deck, baseName, directory, output);
                    outputs.Add(output);
                }
                else
                {
                    int count = deck.Slides.Count;
                    for (int i = 1; i <= count; i++)
                    {
                        var name = count == 1 ? baseName : $"{baseName}_slide_{i.ToString("D" + Math.Max(2, count.ToString().Length))}";
                        var file = Path.Combine(directory, $"{name}.{targetExtension}");
                        ExportSlide(deck, i, file, targetExtension);
                        outputs.Add(file);
                    }
                }
            }
            finally { deck.Close(); }
        }, ct);

        return outputs;
    }

    private static void ExportSlide(dynamic deck, int index, string file, string format)
    {
        double ratio = (double)deck.PageSetup.SlideHeight / (double)deck.PageSetup.SlideWidth;
        deck.Slides.Item(index).Export(file, format.ToUpperInvariant(), ImageWidth, (int)Math.Round(ImageWidth * ratio));
    }

    /// <summary>A self-contained page showing every slide exactly as PowerPoint draws it, with its text as the image description.</summary>
    private static void WriteHtml(dynamic deck, string title, string directory, string output)
    {
        var html = new StringBuilder()
            .Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>").Append(WebUtility.HtmlEncode(title))
            .Append("</title><style>body{margin:0;padding:24px;background:#e5e7eb}img{display:block;width:100%;max-width:1100px;margin:0 auto 24px;box-shadow:0 2px 12px rgba(0,0,0,.25)}</style></head><body>");

        int count = deck.Slides.Count;
        for (int i = 1; i <= count; i++)
        {
            var image = Path.Combine(directory, $"slide{i}.png");
            ExportSlide(deck, i, image, "png");
            html.Append("<img alt=\"").Append(WebUtility.HtmlEncode(GetText(deck.Slides.Item(i))))
                .Append("\" src=\"data:image/png;base64,").Append(Convert.ToBase64String(File.ReadAllBytes(image))).Append("\">");
            File.Delete(image);
        }

        File.WriteAllText(output, html.Append("</body></html>").ToString());
    }

    private static string GetText(dynamic slide)
    {
        var parts = new List<string>();
        int count = slide.Shapes.Count;
        for (int s = 1; s <= count; s++)
        {
            dynamic shape = slide.Shapes.Item(s);
            if ((int)shape.HasTextFrame == -1) parts.Add(((string)shape.TextFrame.TextRange.Text).Trim());
        }
        return string.Join(" - ", parts.Where(p => p.Length > 0)).Replace('\r', ' ');
    }
}

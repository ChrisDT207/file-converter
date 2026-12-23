using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using FileConverter.Infrastructure.Documents;
using ImageMagick;
using Windows.Graphics.Imaging;

namespace FileConverter.Infrastructure.Converters;

public class ImageMagickConverter : IFileConverter
{
    private static readonly HashSet<string> Sources = new()
    {
        "jpg", "jpeg", "png", "webp", "avif", "gif", "tiff", "tif", "bmp", "ico", "heic", "heif", "psd", "svg", "ai", "tga", "hdr", "exr",
        "dds", "pcx", "pnm", "xpm", "j2k", "jp2", "jxl",
        "cr2", "cr3", "nef", "arw", "dng", "raf", "orf", "rw2"
    };

    private static readonly HashSet<string> Targets = new()
    {
        "jpg", "png", "webp", "avif", "gif", "tiff", "bmp", "ico", "psd", "svg", "tga", "dds", "jp2", "pdf", "txt"
    };

    private static readonly uint[] IconSizes = { 256, 128, 64, 48, 32, 16 };

    public string Name => "ImageMagick";
    public int Priority => 95;
    public bool IsAvailable() => true; // runs in-process
    public bool CanConvert(string sourceExtension, string targetExtension) =>
        sourceExtension != targetExtension && Sources.Contains(sourceExtension) && Targets.Contains(targetExtension) &&
        (targetExtension != "txt" || TextRecognizer.IsAvailable);

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var source = FormatPath.GetExtension(sourcePath);
        var baseName = FormatPath.GetBaseName(sourcePath);
        var output = Path.Combine(outputDir, $"{baseName}.{targetExtension}");

        using var frames = source == "ai" ? await LoadIllustratorAsync(sourcePath) : await Task.Run(() => Load(sourcePath, source), ct);

        if (targetExtension == "txt")
        {
            var text = new List<string>();
            foreach (var frame in source is "tif" or "tiff" ? frames.ToList() : frames.Take(1).ToList())
            {
                Flatten(frame);
                text.Add(await TextRecognizer.ReadAsync(frame.ToByteArray(MagickFormat.Png)));
            }
            if (text.All(string.IsNullOrWhiteSpace)) throw new InvalidDataException("No text was found in this image.");
            await File.WriteAllTextAsync(output, string.Join("\n\n", text) + "\n", ct);
            return new[] { output };
        }

        return await Task.Run(() => Write(frames, source, targetExtension, output), ct);
    }

    private static MagickImageCollection Load(string path, string source)
    {
        var settings = new MagickReadSettings { BackgroundColor = MagickColors.Transparent };
        if (source == "svg") settings.Density = new Density(192);

        var frames = new MagickImageCollection();
        frames.Read(path, settings);

        switch (source)
        {
            case "gif" or "webp" or "avif" when frames.Count > 1:
                frames.Coalesce(); // animations store only what changed between frames
                break;
            case "psd":
                KeepOnly(frames, frames[0]); // the first entry is the finished picture, the rest are its layers
                break;
            case "ico":
                KeepOnly(frames, frames.MaxBy(f => (ulong)f.Width * f.Height * 100 + f.Depth)!);
                break;
        }
        foreach (var frame in frames) frame.AutoOrient();
        return frames;
    }

    private static void KeepOnly(MagickImageCollection frames, IMagickImage<byte> keep)
    {
        foreach (var frame in frames.Where(f => f != keep).ToList())
        {
            frames.Remove(frame);
            frame.Dispose();
        }
    }

    /// <summary>Illustrator files normally carry a PDF copy of the artwork.</summary>
    private static async Task<MagickImageCollection> LoadIllustratorAsync(string path)
    {
        try
        {
            var document = await PdfConverter.OpenAsync(path);
            var frames = new MagickImageCollection();
            for (uint i = 0; i < document.PageCount; i++)
            {
                using var page = document.GetPage(i);
                frames.Add(new MagickImage(await PdfConverter.RenderAsync(page, BitmapEncoder.PngEncoderId)));
            }
            return frames;
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException("This Illustrator file was saved without PDF compatibility, so only Illustrator can open it.", ex);
        }
    }

    private static IReadOnlyList<string> Write(MagickImageCollection frames, string source, string target, string output)
    {
        bool isAnimation = source is "gif" or "webp" or "avif" && frames.Count > 1;

        switch (target)
        {
            case "gif" or "webp" when isAnimation:
                if (target == "gif") frames.Optimize();
                foreach (var frame in frames) frame.Quality = 85;
                frames.Write(output, target == "gif" ? MagickFormat.Gif : MagickFormat.WebP);
                return new[] { output };

            case "tiff" or "pdf" when !isAnimation:
                foreach (var frame in frames)
                {
                    if (target == "pdf") PreparePdfPage(frame);
                    else frame.Settings.Compression = CompressionMethod.LZW;
                }
                frames.Write(output, target == "pdf" ? MagickFormat.Pdf : MagickFormat.Tiff);
                return new[] { output };
        }

        // Every page of a multi-page TIFF matters; an animation is represented by its first frame.
        var pages = isAnimation ? frames.Take(1).ToList() : frames.ToList();
        var outputs = new List<string>();
        for (int i = 0; i < pages.Count; i++)
        {
            var file = pages.Count == 1 ? output
                : Path.Combine(Path.GetDirectoryName(output)!, $"{Path.GetFileNameWithoutExtension(output)}_page_{i + 1:D2}.{target}");
            WriteSingle(pages[i], target, file);
            outputs.Add(file);
        }
        return outputs;
    }

    private static void WriteSingle(IMagickImage<byte> image, string target, string file)
    {
        switch (target)
        {
            case "jpg":
                Flatten(image);
                if (image.ColorSpace == ColorSpace.CMYK) image.ColorSpace = ColorSpace.sRGB;
                image.Quality = 92;
                image.Write(file, MagickFormat.Jpeg);
                break;

            case "bmp":
                Flatten(image); // most programs show transparent bitmap pixels as black
                image.Write(file, MagickFormat.Bmp3);
                break;

            case "pdf":
                PreparePdfPage(image);
                image.Write(file, MagickFormat.Pdf);
                break;

            case "ico":
                using (var icon = new MagickImageCollection())
                {
                    var longest = Math.Max(image.Width, image.Height);
                    foreach (var size in IconSizes.Where(s => s <= longest).DefaultIfEmpty(IconSizes[^1]))
                    {
                        var entry = image.Clone();
                        entry.BackgroundColor = MagickColors.Transparent;
                        entry.Resize(size, size);
                        entry.Extent(size, size, Gravity.Center, MagickColors.Transparent); // icons are square; do not stretch
                        icon.Add(entry);
                    }
                    icon.Write(file, MagickFormat.Ico);
                }
                break;

            case "svg":
                // A photo cannot be turned into shapes, so the picture is embedded unchanged.
                File.WriteAllText(file,
                    $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{image.Width}\" height=\"{image.Height}\" viewBox=\"0 0 {image.Width} {image.Height}\">" +
                    $"<image width=\"{image.Width}\" height=\"{image.Height}\" href=\"data:image/png;base64,{Convert.ToBase64String(image.ToByteArray(MagickFormat.Png))}\"/></svg>\n");
                break;

            default:
                image.Quality = target switch { "webp" => 88, "avif" => 65, _ => image.Quality };
                image.Write(file, target switch
                {
                    "png" => MagickFormat.Png,
                    "webp" => MagickFormat.WebP,
                    "avif" => MagickFormat.Avif,
                    "gif" => MagickFormat.Gif,
                    "tiff" => MagickFormat.Tiff,
                    "psd" => MagickFormat.Psd,
                    "tga" => MagickFormat.Tga,
                    "dds" => MagickFormat.Dds,
                    "jp2" => MagickFormat.Jp2,
                    _ => throw new NotSupportedException($"Images cannot be saved as .{target}.")
                });
                break;
        }
    }

    private static void Flatten(IMagickImage<byte> image)
    {
        image.BackgroundColor = MagickColors.White;
        image.Alpha(AlphaAction.Remove);
    }

    private static void PreparePdfPage(IMagickImage<byte> image)
    {
        Flatten(image);
        // Without a usable resolution a phone photo becomes a page more than a metre wide.
        var density = image.Density.ChangeUnits(DensityUnit.PixelsPerInch);
        double dpi = density.X is >= 72 and <= 1200 ? density.X : 96;
        dpi = Math.Max(dpi, Math.Max(image.Width, image.Height) / 11.69);
        image.Density = new Density(dpi, dpi, DensityUnit.PixelsPerInch);
        image.Settings.Compression = CompressionMethod.JPEG;
        image.Quality = 92;
    }
}

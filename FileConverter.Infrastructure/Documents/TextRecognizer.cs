using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace FileConverter.Infrastructure.Documents;

/// <summary>Reads text from pictures with the recognition engine included in Windows. Nothing leaves the computer.</summary>
public static class TextRecognizer
{
    private static readonly Lazy<OcrEngine?> Engine = new(OcrEngine.TryCreateFromUserProfileLanguages);

    private static readonly SemaphoreSlim Turn = new(1, 1); // the engine handles one picture at a time

    public static bool IsAvailable => Engine.Value != null;

    public static async Task<string> ReadAsync(byte[] image)
    {
        var engine = Engine.Value ?? throw new InvalidOperationException("Windows has no text recognition language installed.");
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(image));
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);

        var scale = Math.Min(1.0, (double)OcrEngine.MaxImageDimension / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)(decoder.PixelWidth * scale),
            ScaledHeight = (uint)(decoder.PixelHeight * scale),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        await Turn.WaitAsync();
        try
        {
            var result = await engine.RecognizeAsync(bitmap);
            return string.Join("\n", result.Lines.Select(l => l.Text));
        }
        finally { Turn.Release(); }
    }
}

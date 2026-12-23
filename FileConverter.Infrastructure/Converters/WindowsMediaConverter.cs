using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using ImageMagick;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace FileConverter.Infrastructure.Converters;

/// <summary>
/// Audio and video using the codecs included in Windows, so the common formats work without installing anything.
/// FFmpeg takes over when it is present because it knows far more formats.
/// </summary>
public class WindowsMediaConverter : IFileConverter
{
    private static readonly HashSet<string> AudioSources = new() { "mp3", "wav", "flac", "aac", "m4a", "wma", "alac", "ogg", "oga", "opus", "amr", "aiff" };
    private static readonly HashSet<string> VideoSources = new() { "mp4", "m4v", "mov", "mkv", "avi", "wmv", "asf", "webm", "3gp", "ts", "m2ts" };
    private static readonly HashSet<string> AudioTargets = new() { "mp3", "wav", "flac", "m4a", "aac", "wma", "alac" };

    public string Name => "Windows media engine";
    public int Priority => 70;
    public bool IsAvailable() => true;

    public bool CanConvert(string sourceExtension, string targetExtension)
    {
        if (sourceExtension == targetExtension) return false;
        if (sourceExtension == "gif") return targetExtension == "mp4";
        if (AudioSources.Contains(sourceExtension)) return AudioTargets.Contains(targetExtension);
        return VideoSources.Contains(sourceExtension) && (AudioTargets.Contains(targetExtension) || targetExtension is "mp4" or "wmv" or "gif" or "webp");
    }

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var output = Path.GetFullPath(Path.Combine(outputDir, $"{FormatPath.GetBaseName(sourcePath)}.{targetExtension}"));
        var source = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(sourcePath));

        if (FormatPath.GetExtension(sourcePath) == "gif") await AnimationToVideoAsync(sourcePath, output, ct);
        else if (targetExtension is "gif" or "webp") await VideoToAnimationAsync(source, output, targetExtension, ct);
        else await TranscodeAsync(source, output, targetExtension, ct);
        return new[] { output };
    }

    private static async Task TranscodeAsync(StorageFile source, string output, string target, CancellationToken ct)
    {
        MediaEncodingProfile original;
        try { original = await MediaEncodingProfile.CreateFromFileAsync(source).AsTask(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new NotSupportedException("Windows cannot read this media file. Installing FFmpeg adds support for more formats.", ex);
        }
        if (original.Audio == null && AudioTargets.Contains(target)) throw new InvalidDataException("This video has no sound to extract.");

        const AudioEncodingQuality quality = AudioEncodingQuality.High;
        var profile = target switch
        {
            "mp3" => MediaEncodingProfile.CreateMp3(quality),
            "wav" => MediaEncodingProfile.CreateWav(quality),
            "flac" => MediaEncodingProfile.CreateFlac(quality),
            "alac" => MediaEncodingProfile.CreateAlac(quality),
            "wma" => MediaEncodingProfile.CreateWma(quality),
            "m4a" or "aac" => MediaEncodingProfile.CreateM4a(quality),
            "wmv" => MediaEncodingProfile.CreateWmv(VideoEncodingQuality.Auto),
            _ => MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto)
        };
        if (target == "aac") profile.Container = new ContainerEncodingProperties { Subtype = MediaEncodingSubtypes.AacAdts };
        if (profile.Video != null && original.Video is { Width: > 0 } video)
        {
            profile.Video.Width = video.Width / 2 * 2; // the encoders need even dimensions
            profile.Video.Height = video.Height / 2 * 2;
            if (video.FrameRate.Numerator > 0)
            {
                profile.Video.FrameRate.Numerator = video.FrameRate.Numerator;
                profile.Video.FrameRate.Denominator = video.FrameRate.Denominator;
            }
            profile.Video.Bitrate = (uint)Math.Clamp(profile.Video.Width * (double)profile.Video.Height * 4, 1_000_000, 25_000_000);
        }
        if (profile.Audio != null && target is not "mp3" && original.Audio is { SampleRate: 44100 or 48000, ChannelCount: 1 or 2 } audio)
        {
            profile.Audio.SampleRate = audio.SampleRate;
            profile.Audio.ChannelCount = audio.ChannelCount;
        }
        if (original.Audio == null) profile.Audio = null;

        var destination = await CreateFileAsync(output);
        var prepared = await new MediaTranscoder { AlwaysReencode = true }.PrepareFileTranscodeAsync(source, destination, profile).AsTask(ct);
        if (!prepared.CanTranscode)
        {
            throw new NotSupportedException(prepared.FailureReason == TranscodeFailureReason.CodecNotFound
                ? "Windows has no codec for this file. Installing FFmpeg adds support for more formats."
                : $"Windows cannot convert this media file ({prepared.FailureReason}).");
        }
        await prepared.TranscodeAsync().AsTask(ct);
    }

    private static async Task<StorageFile> CreateFileAsync(string path)
    {
        await File.WriteAllBytesAsync(path, Array.Empty<byte>());
        return await StorageFile.GetFileFromPathAsync(path);
    }

    private static async Task VideoToAnimationAsync(StorageFile source, string output, string target, CancellationToken ct)
    {
        const int framesPerSecond = 10, maxSeconds = 30, maxWidth = 480;

        var clip = await MediaClip.CreateFromFileAsync(source).AsTask(ct);
        var composition = new MediaComposition();
        composition.Clips.Add(clip);
        var video = clip.GetVideoEncodingProperties();
        int width = (int)Math.Min(video.Width, maxWidth), height = (int)Math.Round(video.Height * (double)width / video.Width);

        var length = Math.Min(clip.OriginalDuration.TotalSeconds, maxSeconds);
        var times = Enumerable.Range(0, Math.Max(1, (int)(length * framesPerSecond))).Select(i => TimeSpan.FromSeconds((double)i / framesPerSecond)).ToList();

        using var animation = new MagickImageCollection();
        foreach (var batch in times.Chunk(50))
        {
            foreach (var thumbnail in await composition.GetThumbnailsAsync(batch, width, height, VideoFramePrecision.NearestFrame).AsTask(ct))
            {
                using (thumbnail)
                {
                    animation.Add(new MagickImage(thumbnail.AsStreamForRead()) { AnimationDelay = 100 / framesPerSecond, AnimationIterations = 0 });
                }
            }
        }
        await Task.Run(() =>
        {
            if (target == "gif")
            {
                animation.Quantize(new QuantizeSettings { Colors = 256 });
                animation.OptimizeTransparency();
            }
            animation.Write(output, target == "gif" ? MagickFormat.Gif : MagickFormat.WebP);
        }, ct);
    }

    private static async Task AnimationToVideoAsync(string sourcePath, string output, CancellationToken ct)
    {
        var work = Directory.CreateTempSubdirectory("FileConverter_frames");
        try
        {
            using var frames = new MagickImageCollection(sourcePath);
            frames.Coalesce();
            uint width = Math.Max(2, frames[0].Width / 2 * 2), height = Math.Max(2, frames[0].Height / 2 * 2);

            var composition = new MediaComposition();
            for (int i = 0; i < frames.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                frames[i].BackgroundColor = MagickColors.White;
                frames[i].Alpha(AlphaAction.Remove);
                frames[i].Crop(width, height);
                frames[i].ResetPage();
                var file = Path.Combine(work.FullName, $"{i}.png");
                frames[i].Write(file);
                var delay = frames[i].AnimationDelay <= 1 ? 10 : frames[i].AnimationDelay; // browsers show 0 and 1 as 100 ms
                composition.Clips.Add(await MediaClip.CreateFromImageFileAsync(await StorageFile.GetFileFromPathAsync(file), TimeSpan.FromSeconds(delay / 100.0)).AsTask(ct));
            }

            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD720p);
            profile.Audio = null;
            profile.Video.Width = width;
            profile.Video.Height = height;
            profile.Video.Bitrate = (uint)Math.Clamp(width * (double)height * 6, 1_000_000, 20_000_000);

            var result = await composition.RenderToFileAsync(await CreateFileAsync(output), MediaTrimmingPreference.Precise, profile).AsTask(ct);
            if (result != TranscodeFailureReason.None) throw new InvalidOperationException($"Windows could not create the video ({result}).");
        }
        finally
        {
            try { work.Delete(true); }
            catch (IOException) { /* still held by the media engine for a moment; it is in the temp folder */ }
        }
    }
}

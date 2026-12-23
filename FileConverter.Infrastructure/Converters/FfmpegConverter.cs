using CliWrap;
using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using Microsoft.Extensions.Logging;

namespace FileConverter.Infrastructure.Converters;

public class FfmpegConverter : IFileConverter
{
    private readonly IBinaryLocator _binaryLocator;
    private readonly ILogger<FfmpegConverter> _logger;

    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "wav", "flac", "aac", "ogg", "oga", "m4a", "wma", "alac", "aiff", "opus", "amr", "au", "voc"
    };

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "mkv", "mov", "avi", "webm", "flv", "wmv", "m4v", "3gp", "ts", "m2ts", "vob", "ogv", "asf", "rmvb"
    };

    private static readonly HashSet<string> AnimationExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "gif", "webp"
    };

    public FfmpegConverter(IBinaryLocator binaryLocator, ILogger<FfmpegConverter> logger)
    {
        _binaryLocator = binaryLocator;
        _logger = logger;
    }

    public string Name => "FFmpeg Media Converter";
    public int Priority => 100;

    public bool IsAvailable() => _binaryLocator.IsBinaryAvailable("ffmpeg");

    public bool CanConvert(string sourceExtension, string targetExtension)
    {
        var src = sourceExtension.TrimStart('.').ToLowerInvariant();
        var tgt = targetExtension.TrimStart('.').ToLowerInvariant();

        // 1. Audio to Audio
        if (AudioExts.Contains(src) && AudioExts.Contains(tgt)) return true;

        // 2. Video to Video
        if (VideoExts.Contains(src) && VideoExts.Contains(tgt)) return true;

        // 3. Video to Audio (extraction)
        if (VideoExts.Contains(src) && AudioExts.Contains(tgt)) return true;

        // 4. Video to Animation (gif / webp)
        if (VideoExts.Contains(src) && AnimationExts.Contains(tgt)) return true;

        return false;
    }

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, 
        string targetExtension, 
        string outputDir, 
        IProgress<int>? progress = null, 
        CancellationToken ct = default)
    {
        var ffmpegExe = _binaryLocator.GetBinaryPathOrThrow("ffmpeg");
        var cleanTarget = targetExtension.TrimStart('.').ToLowerInvariant();
        var baseName = FormatPath.GetBaseName(sourcePath);
        var outputPath = Path.Combine(outputDir, $"{baseName}.{cleanTarget}");

        Directory.CreateDirectory(outputDir);
        progress?.Report(10);

        var srcExt = Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant();
        var arguments = BuildArguments(sourcePath, outputPath, srcExt, cleanTarget);

        _logger.LogInformation("Executing FFmpeg conversion: {Exe} {Args}", ffmpegExe, arguments);

        var errors = new System.Text.StringBuilder();
        var result = await CliWrap.Cli.Wrap(ffmpegExe)
            .WithArguments("-nostdin -hide_banner -loglevel error " + arguments)
            .WithStandardErrorPipe(PipeTarget.ToStringBuilder(errors))
            .WithValidation(CommandResultValidation.None)
            .ExecuteAsync(ct);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException("FFmpeg could not convert this file. " + errors.ToString().Trim().Split('\n')[0]);
        }

        progress?.Report(100);

        if (!File.Exists(outputPath))
        {
            throw new FileNotFoundException($"FFmpeg did not produce output file at '{outputPath}'.");
        }

        return new[] { outputPath };
    }

    // Even dimensions and 4:2:0 colour, without which many players refuse the file.
    private const string H264 = "-c:v libx264 -crf 20 -pix_fmt yuv420p -vf \"scale=trunc(iw/2)*2:trunc(ih/2)*2\"";

    private static string BuildArguments(string input, string output, string srcExt, string tgtExt)
    {
        // Video to Animated GIF
        if (VideoExts.Contains(srcExt) && tgtExt == "gif")
        {
            return $"-y -i \"{input}\" -vf \"fps=15,scale='min(480,iw)':-1:flags=lanczos,split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse\" -loop 0 \"{output}\"";
        }

        // Video to Animated WebP
        if (VideoExts.Contains(srcExt) && tgtExt == "webp")
        {
            return $"-y -i \"{input}\" -an -vcodec libwebp -filter:v fps=20 -lossless 0 -compression_level 4 -q:v 70 -loop 0 \"{output}\"";
        }

        // Anything to audio. -vn also drops embedded cover art, which most audio containers reject.
        if (AudioExts.Contains(tgtExt))
        {
            var codec = tgtExt switch
            {
                "mp3" => "-acodec libmp3lame -q:a 2",
                "wav" => "-acodec pcm_s16le",
                "flac" => "-acodec flac",
                "aac" or "m4a" => "-acodec aac -b:a 192k",
                "ogg" or "oga" => "-acodec libvorbis -q:a 5",
                "opus" => "-acodec libopus -b:a 128k",
                "wma" => "-acodec wmav2 -b:a 192k",
                "alac" => "-acodec alac -f ipod",
                _ => string.Empty
            };
            return $"-y -i \"{input}\" -vn {codec} \"{output}\"";
        }

        // Video to Video
        if (tgtExt is "webm")
        {
            return $"-y -i \"{input}\" -c:v libvpx-vp9 -b:v 2M -c:a libopus \"{output}\"";
        }
        if (tgtExt is "avi")
        {
            return $"-y -i \"{input}\" -c:v mpeg4 -q:v 3 -c:a mp3 \"{output}\"";
        }
        if (tgtExt is "wmv" or "asf")
        {
            return $"-y -i \"{input}\" -c:v wmv2 -b:v 2M -c:a wmav2 \"{output}\"";
        }
        if (tgtExt is "ogv")
        {
            return $"-y -i \"{input}\" -c:v libtheora -q:v 6 -c:a libvorbis \"{output}\"";
        }
        if (tgtExt is "flv")
        {
            return $"-y -i \"{input}\" -c:v flv -c:a mp3 \"{output}\"";
        }
        if (tgtExt is "mkv")
        {
            return $"-y -i \"{input}\" {H264} -c:a aac \"{output}\"";
        }

        // Standard MP4 / MOV / M4V
        return $"-y -i \"{input}\" {H264} -c:a aac -movflags +faststart \"{output}\"";
    }
}

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using CliWrap;
using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using Microsoft.Extensions.Logging;
using SharpCompress.Readers;

namespace FileConverter.Infrastructure.Converters;

/// <summary>
/// ZIP, TAR and TAR.GZ are handled in-process. Other formats use 7-Zip when it is installed, or the archive tool that
/// ships with Windows.
/// </summary>
public class ArchiveConverter : IFileConverter
{
    private static readonly HashSet<string> Sources = new() { "zip", "7z", "tar", "tar.gz", "tgz", "tar.bz2", "tar.xz", "rar", "iso", "cab", "wim", "gz", "xz" };

    private readonly IBinaryLocator _binaryLocator;
    private readonly ILogger<ArchiveConverter> _logger;
    private readonly Lazy<bool> _windowsTarWritesAll;

    public ArchiveConverter(IBinaryLocator binaryLocator, ILogger<ArchiveConverter> logger)
    {
        _binaryLocator = binaryLocator;
        _logger = logger;
        _windowsTarWritesAll = new Lazy<bool>(ProbeWindowsTar);
    }

    private static string WindowsTar => Path.Combine(Environment.SystemDirectory, "tar.exe");
    private string? SevenZip => _binaryLocator.FindBinary("7z");

    public string Name => "Archive engine";
    public int Priority => 85;
    public bool IsAvailable() => true;

    public bool CanConvert(string sourceExtension, string targetExtension)
    {
        if (sourceExtension == targetExtension || !Sources.Contains(sourceExtension)) return false;
        if (sourceExtension is "iso" or "cab" && SevenZip == null && !File.Exists(WindowsTar)) return false;
        if (sourceExtension is "wim" && SevenZip == null) return false;
        return targetExtension switch
        {
            "zip" or "tar" or "tar.gz" => true,
            "7z" => SevenZip != null || _windowsTarWritesAll.Value,
            "tar.bz2" or "tar.xz" => _windowsTarWritesAll.Value,
            _ => false
        };
    }

    /// <summary>Older Windows 10 builds ship a tar.exe without the LZMA support that 7z and xz need.</summary>
    private static bool ProbeWindowsTar()
    {
        if (!File.Exists(WindowsTar)) return false;
        using var process = Process.Start(new ProcessStartInfo(WindowsTar, "--version") { RedirectStandardOutput = true, CreateNoWindow = true, UseShellExecute = false });
        var version = process?.StandardOutput.ReadToEnd() ?? "";
        return version.Contains("liblzma") && version.Contains("bz2lib");
    }

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var source = FormatPath.GetExtension(sourcePath);
        var baseName = FormatPath.GetBaseName(sourcePath);
        var output = Path.GetFullPath(Path.Combine(outputDir, $"{baseName}.{targetExtension}"));
        var contents = Directory.CreateTempSubdirectory("FileConverter_archive").FullName;

        try
        {
            await ExtractAsync(Path.GetFullPath(sourcePath), source, baseName, contents, ct);
            if (!Directory.EnumerateFileSystemEntries(contents).Any()) throw new InvalidDataException("The archive is empty or could not be read.");
            await PackAsync(contents, output, targetExtension, ct);
            return new[] { output };
        }
        finally
        {
            try { Directory.Delete(contents, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogWarning(ex, "Could not clean up {Path}", contents); }
        }
    }

    private async Task ExtractAsync(string path, string source, string baseName, string destination, CancellationToken ct)
    {
        switch (source)
        {
            case "zip":
                await Task.Run(() => ZipFile.ExtractToDirectory(path, destination, GetZipNameEncoding(path)), ct);
                return;

            case "tar":
                await TarFile.ExtractToDirectoryAsync(path, destination, false, ct);
                return;

            case "tar.gz" or "tgz":
                await using (var file = File.OpenRead(path))
                await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
                {
                    await TarFile.ExtractToDirectoryAsync(gzip, destination, false, ct);
                }
                return;

            case "gz" or "xz": // one compressed file rather than an archive
                await using (var file = File.OpenRead(path))
                await using (Stream inner = source == "gz" ? new GZipStream(file, CompressionMode.Decompress) : new SharpCompress.Compressors.Xz.XZStream(file))
                await using (var target = File.Create(Path.Combine(destination, baseName)))
                {
                    await inner.CopyToAsync(target, ct);
                }
                return;

            case "tar.bz2" or "tar.xz" when File.Exists(WindowsTar):
                await RunAsync(WindowsTar, a => a.Add("-xf").Add(path).Add("-C").Add(destination), ct);
                return;
        }

        if (SevenZip != null && source is not ("tar.bz2" or "tar.xz"))
        {
            // An explicit dummy password makes encrypted archives fail instead of waiting for one to be typed.
            await RunAsync(SevenZip, a => a.Add("x").Add(path).Add("-o" + destination).Add("-y").Add("-p?"), ct);
            return;
        }
        if (source is "iso" or "cab")
        {
            await RunAsync(WindowsTar, a => a.Add("-xf").Add(path).Add("-C").Add(destination), ct);
            return;
        }
        await Task.Run(() => ExtractWithSharpCompress(path, destination, ct), ct);
    }

    /// <summary>Older tools store names in the DOS code page without saying so; read as UTF-8 those lose their accents.</summary>
    private static Encoding GetZipNameEncoding(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Read, Encoding.UTF8);
        if (!zip.Entries.Any(e => e.FullName.Contains('\uFFFD'))) return Encoding.UTF8;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(437);
    }

    private static void ExtractWithSharpCompress(string path, string destination, CancellationToken ct)
    {
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        using var archive = SharpCompress.Archives.ArchiveFactory.Open(path);
        using var reader = archive.ExtractAllEntries();
        while (reader.MoveToNextEntry())
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.GetFullPath(Path.Combine(root, reader.Entry.Key ?? ""));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The archive contains an unsafe path.");
            if (reader.Entry.IsDirectory) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var file = File.Create(target);
            reader.WriteEntryTo(file);
        }
    }

    private async Task PackAsync(string contents, string output, string target, CancellationToken ct)
    {
        switch (target)
        {
            case "zip":
                await Task.Run(() => ZipFile.CreateFromDirectory(contents, output, CompressionLevel.Optimal, false, Encoding.UTF8), ct);
                return;
            case "tar":
                await TarFile.CreateFromDirectoryAsync(contents, output, false, ct);
                return;
            case "tar.gz":
                await using (var file = File.Create(output))
                await using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
                {
                    await TarFile.CreateFromDirectoryAsync(contents, gzip, false, ct);
                }
                return;
            case "7z" when SevenZip != null:
                await RunAsync(SevenZip, a => a.Add("a").Add("-t7z").Add("-y").Add(output).Add(Path.Combine(contents, "*")), ct);
                return;
            default:
                var format = target switch { "7z" => "--format=7zip", "tar.bz2" => "-j", _ => "-J" };
                // Listing the entries keeps the "./" prefix out of the archive.
                await RunAsync(WindowsTar, a => a.Add("-cf").Add(output).Add(format).Add("-C").Add(contents)
                    .Add(Directory.GetFileSystemEntries(contents).Select(e => "./" + Path.GetFileName(e))), ct);
                return;
        }
    }

    private static async Task RunAsync(string exe, Action<CliWrap.Builders.ArgumentsBuilder> arguments, CancellationToken ct)
    {
        var errors = new StringBuilder();
        var result = await CliWrap.Cli.Wrap(exe)
            .WithArguments(arguments)
            .WithStandardErrorPipe(PipeTarget.ToStringBuilder(errors))
            .WithValidation(CommandResultValidation.None)
            .ExecuteAsync(ct);
        if (result.ExitCode == 0) return;

        var message = errors.ToString();
        throw new InvalidDataException(message.Contains("password", StringComparison.OrdinalIgnoreCase)
            ? "This archive is password-protected."
            : "The archive could not be read or written. " + message.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim());
    }
}

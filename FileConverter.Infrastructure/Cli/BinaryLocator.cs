using System.Collections.Concurrent;
using FileConverter.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace FileConverter.Infrastructure.Cli;

public class BinaryLocator : IBinaryLocator
{
    private readonly ILogger<BinaryLocator> _logger;
    private readonly ConcurrentDictionary<string, string?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public BinaryLocator(ILogger<BinaryLocator> logger)
    {
        _logger = logger;
    }

    public string? FindBinary(string binaryName)
    {
        var cleanName = Path.GetFileNameWithoutExtension(binaryName).ToLowerInvariant();

        if (_cache.TryGetValue(cleanName, out var cachedPath))
        {
            return cachedPath;
        }

        var resolvedPath = ResolveBinaryPath(cleanName);
        _cache[cleanName] = resolvedPath;

        if (resolvedPath != null)
        {
            _logger.LogInformation("Discovered CLI binary '{Binary}': {Path}", cleanName, resolvedPath);
        }
        else
        {
            _logger.LogDebug("Binary '{Binary}' not found on system PATH or default directories.", cleanName);
        }

        return resolvedPath;
    }

    public bool IsBinaryAvailable(string binaryName)
    {
        if (binaryName.Equals("powerpnt", StringComparison.OrdinalIgnoreCase) ||
            binaryName.Equals("powerpoint", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Type.GetTypeFromProgID("PowerPoint.Application") != null) return true;
            }
            catch { }
        }

        if (binaryName.Equals("winword", StringComparison.OrdinalIgnoreCase) ||
            binaryName.Equals("word", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Type.GetTypeFromProgID("Word.Application") != null) return true;
            }
            catch { }
        }

        if (binaryName.Equals("excel", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Type.GetTypeFromProgID("Excel.Application") != null) return true;
            }
            catch { }
        }

        return FindBinary(binaryName) != null;
    }

    public string GetBinaryPathOrThrow(string binaryName)
    {
        var path = FindBinary(binaryName);
        if (string.IsNullOrEmpty(path))
        {
            throw new FileNotFoundException($"Required binary '{binaryName}' is not installed or could not be found on the system.");
        }
        return path;
    }

    public Dictionary<string, bool> GetToolsStatus()
    {
        var tools = new[] { "soffice", "pandoc", "msedge", "ffmpeg", "7z", "blender", "powerpnt", "winword", "excel" };
        var status = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in tools)
        {
            status[tool] = IsBinaryAvailable(tool);
        }
        return status;
    }

    private string? ResolveBinaryPath(string name)
    {
        // 1. Check App local tools directory first
        var appBase = AppDomain.CurrentDomain.BaseDirectory;
        var localCandidates = new[]
        {
            Path.Combine(appBase, "tools", $"{name}.exe"),
            Path.Combine(appBase, "tools", name, $"{name}.exe"),
            Path.Combine(appBase, $"{name}.exe")
        };

        foreach (var c in localCandidates)
        {
            if (File.Exists(c)) return Path.GetFullPath(c);
        }

        // 2. Check PATH environment variable
        var pathFromEnv = FindInPath(name);
        if (pathFromEnv != null) return pathFromEnv;

        // 3. Search standard Windows installation locations based on tool
        switch (name)
        {
            case "soffice" or "libreoffice":
                return ProbePaths(
                    @"C:\Program Files\LibreOffice\program\soffice.exe",
                    @"C:\Program Files (x86)\LibreOffice\program\soffice.exe"
                );

            case "pandoc":
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return ProbePaths(
                    Path.Combine(localAppData, "Pandoc", "pandoc.exe"),
                    @"C:\Program Files\Pandoc\pandoc.exe",
                    @"C:\Program Files (x86)\Pandoc\pandoc.exe"
                );

            case "magick":
                var imPath = ProbeWildcard(@"C:\Program Files", "ImageMagick*", "magick.exe")
                             ?? ProbeWildcard(@"C:\Program Files (x86)", "ImageMagick*", "magick.exe");
                return imPath ?? ProbePaths(
                    @"C:\Program Files\ImageMagick\magick.exe",
                    @"C:\Program Files (x86)\ImageMagick\magick.exe"
                );

            case "ffmpeg":
                var ffmpegLocal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ffmpeg", "bin", "ffmpeg.exe");
                return ProbePaths(
                    @"C:\ffmpeg\bin\ffmpeg.exe",
                    @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
                    @"C:\tools\ffmpeg\bin\ffmpeg.exe",
                    ffmpegLocal
                ) ?? ProbeWildcard(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages"), "*ffmpeg*", "ffmpeg.exe");

            case "7z" or "7za":
                return ProbePaths(
                    @"C:\Program Files\7-Zip\7z.exe",
                    @"C:\Program Files (x86)\7-Zip\7z.exe"
                );

            case "msedge":
                return ProbePaths(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"));

            case "chrome":
                return ProbePaths(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"));

            case "blender":
                return ProbeWildcard(@"C:\Program Files\Blender Foundation", "Blender*", "blender.exe");

            case "powerpnt" or "powerpoint":
                return ProbePaths(
                    @"C:\Program Files\Microsoft Office\root\Office16\POWERPNT.EXE",
                    @"C:\Program Files (x86)\Microsoft Office\root\Office16\POWERPNT.EXE",
                    @"C:\Program Files\Microsoft Office\Office16\POWERPNT.EXE",
                    @"C:\Program Files (x86)\Microsoft Office\Office16\POWERPNT.EXE",
                    @"C:\Program Files\Microsoft Office\Office15\POWERPNT.EXE",
                    @"C:\Program Files (x86)\Microsoft Office\Office15\POWERPNT.EXE"
                ) ?? ProbeWildcard(@"C:\Program Files\Microsoft Office", "*", "POWERPNT.EXE")
                  ?? ProbeWildcard(@"C:\Program Files (x86)\Microsoft Office", "*", "POWERPNT.EXE");

            case "winword" or "word":
                return ProbePaths(
                    @"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE",
                    @"C:\Program Files (x86)\Microsoft Office\root\Office16\WINWORD.EXE",
                    @"C:\Program Files\Microsoft Office\Office16\WINWORD.EXE",
                    @"C:\Program Files (x86)\Microsoft Office\Office16\WINWORD.EXE",
                    @"C:\Program Files\Microsoft Office\Office15\WINWORD.EXE",
                    @"C:\Program Files (x86)\Microsoft Office\Office15\WINWORD.EXE"
                ) ?? ProbeWildcard(@"C:\Program Files\Microsoft Office", "*", "WINWORD.EXE")
                  ?? ProbeWildcard(@"C:\Program Files (x86)\Microsoft Office", "*", "WINWORD.EXE");

            case "excel":
                return ProbePaths(
                    @"C:\Program Files\Microsoft Office\root\Office16\EXCEL.EXE",
                    @"C:\Program Files (x86)\Microsoft Office\root\Office16\EXCEL.EXE",
                    @"C:\Program Files\Microsoft Office\Office16\EXCEL.EXE",
                    @"C:\Program Files (x86)\Microsoft Office\Office16\EXCEL.EXE",
                    @"C:\Program Files\Microsoft Office\Office15\EXCEL.EXE",
                    @"C:\Program Files (x86)\Microsoft Office\Office15\EXCEL.EXE"
                ) ?? ProbeWildcard(@"C:\Program Files\Microsoft Office", "*", "EXCEL.EXE")
                  ?? ProbeWildcard(@"C:\Program Files (x86)\Microsoft Office", "*", "EXCEL.EXE");

            default:
                return null;
        }
    }

    private static string? FindInPath(string binaryName)
    {
        var exeName = binaryName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? binaryName : $"{binaryName}.exe";
        var envPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(envPath)) return null;

        var paths = envPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var path in paths)
        {
            try
            {
                var full = Path.Combine(path.Trim('\"'), exeName);
                if (File.Exists(full)) return Path.GetFullPath(full);
            }
            catch
            {
                // Ignore invalid paths in PATH
            }
        }

        return null;
    }

    private static string? ProbePaths(params string[] paths)
    {
        foreach (var path in paths)
        {
            if (File.Exists(path)) return Path.GetFullPath(path);
        }
        return null;
    }

    private static string? ProbeWildcard(string baseDir, string dirPattern, string targetExe)
    {
        try
        {
            if (!Directory.Exists(baseDir)) return null;
            var dirs = Directory.GetDirectories(baseDir, dirPattern);
            foreach (var dir in dirs)
            {
                var subFile = Path.Combine(dir, targetExe);
                if (File.Exists(subFile)) return Path.GetFullPath(subFile);

                var binSubFile = Path.Combine(dir, "bin", targetExe);
                if (File.Exists(binSubFile)) return Path.GetFullPath(binSubFile);
            }
        }
        catch
        {
            // Ignore security/IO exceptions on directories
        }
        return null;
    }
}

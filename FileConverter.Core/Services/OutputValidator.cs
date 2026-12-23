using System.Text;

namespace FileConverter.Core.Services;

/// <summary>
/// Checks that a converter produced a real file of the requested format, so a PDF named ".png" or an empty file
/// is reported as a failure instead of being handed to the user.
/// </summary>
public static class OutputValidator
{
    public static void EnsureValid(IReadOnlyList<string> outputs, string target)
    {
        if (outputs.Count == 0) throw new InvalidDataException("The converter did not produce a file.");

        foreach (var path in outputs)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0) throw new InvalidDataException("The converter did not produce a file.");
            if (!path.EndsWith("." + target, StringComparison.OrdinalIgnoreCase) || !HasExpectedSignature(path, target))
            {
                throw new InvalidDataException($"The converter did not produce a valid .{target} file.");
            }
        }
    }

    /// <summary>
    /// Spots damaged, mislabelled and password-protected files before a converter turns them into nonsense or a cryptic error.
    /// Only covers formats that other programs would refuse too; loosely labelled files such as HTML saved as .xls still get a chance.
    /// </summary>
    public static void EnsureReadable(string path, string source)
    {
        var isOfficePackage = source is "docx" or "docm" or "xlsx" or "xlsm" or "xlsb" or "pptx" or "pptm";
        if (!isOfficePackage && source is not ("pdf" or "odt" or "ods" or "odp" or "epub" or "zip" or "7z")) return;
        if (HasExpectedSignature(path, source)) return;

        // Office wraps password-protected documents in the older container format.
        throw new InvalidDataException(isOfficePackage && HasExpectedSignature(path, "doc")
            ? "The file is password-protected. Remove the password and try again."
            : $"The file is damaged or is not really a .{source} file.");
    }

    private static bool HasExpectedSignature(string path, string target)
    {
        var buffer = new byte[512];
        int read;
        using (var fs = File.OpenRead(path)) read = fs.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var head = Encoding.Latin1.GetString(buffer, 0, read);

        bool At(int offset, string magic) => string.CompareOrdinal(head, offset, magic, 0, magic.Length) == 0;

        return target switch
        {
            "pdf" => head.Contains("%PDF-"),
            "docx" or "docm" or "odt" or "xlsx" or "xlsm" or "xlsb" or "ods" or "pptx" or "pptm" or "odp" or "epub" or "zip" or "3mf" => At(0, "PK"),
            "doc" or "xls" or "ppt" => At(0, "\u00D0\u00CF\u0011\u00E0"),
            "rtf" => At(0, "{\\rtf"),
            "png" => At(1, "PNG"),
            "jpg" or "jpeg" => At(0, "\u00FF\u00D8\u00FF"),
            "gif" => At(0, "GIF8"),
            "webp" => At(0, "RIFF") && At(8, "WEBP"),
            "avif" => At(4, "ftyp"),
            "bmp" => At(0, "BM"),
            "tif" or "tiff" => At(0, "II") || At(0, "MM"),
            "ico" => At(0, "\0\0\u0001\0"),
            "psd" => At(0, "8BPS"),
            "dds" => At(0, "DDS "),
            "wav" => At(0, "RIFF") && At(8, "WAVE"),
            "aiff" => At(0, "FORM"),
            "flac" => At(0, "fLaC"),
            "ogg" or "oga" or "opus" or "ogv" => At(0, "OggS"),
            "mp4" or "m4a" or "m4v" or "mov" => At(4, "ftyp"),
            "avi" => At(0, "RIFF") && At(8, "AVI"),
            "mkv" or "webm" => At(0, "\u001A\u0045\u00DF\u00A3"),
            "wmv" or "wma" or "asf" => At(0, "\u0030\u0026\u00B2\u0075"),
            "7z" => At(0, "7z\u00BC\u00AF"),
            "tar" => At(257, "ustar"),
            "tar.gz" or "tgz" => At(0, "\u001F\u008B"),
            "tar.bz2" => At(0, "BZh"),
            "tar.xz" => At(0, "\u00FD7zXZ"),
            "glb" => At(0, "glTF\u0002"),
            _ => true
        };
    }
}

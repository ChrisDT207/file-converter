namespace FileConverter.Core.Models;

/// <summary>Path helpers that understand two-part extensions such as ".tar.gz".</summary>
public static class FormatPath
{
    private static readonly string[] CompoundExtensions = { "tar.gz", "tar.bz2", "tar.xz" };

    /// <summary>Lower-case extension without the leading dot ("tar.gz" for "backup.tar.gz").</summary>
    public static string GetExtension(string path)
    {
        var name = Path.GetFileName(path);
        foreach (var compound in CompoundExtensions)
        {
            if (name.Length > compound.Length + 1 && name.EndsWith("." + compound, StringComparison.OrdinalIgnoreCase))
            {
                return compound;
            }
        }
        return Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
    }

    /// <summary>File name without its (possibly two-part) extension. Other dots in the name are kept.</summary>
    public static string GetBaseName(string path)
    {
        var name = Path.GetFileName(path);
        var ext = GetExtension(name);
        return ext.Length == 0 ? name : name[..^(ext.Length + 1)];
    }

    public static string Clean(string extension) => extension.Trim().TrimStart('.').ToLowerInvariant();
}

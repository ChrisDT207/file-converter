namespace FileConverter.Core.Interfaces;

public interface IFileConverter
{
    string Name { get; }

    /// <summary>
    /// Higher runs first. Converters below <see cref="LastResortPriority"/> give a simplified result and are only
    /// used when neither a better converter nor a two-step route is available.
    /// </summary>
    int Priority { get; }

    const int LastResortPriority = 50;

    bool IsAvailable();
    bool CanConvert(string sourceExtension, string targetExtension);

    /// <summary>
    /// Converts a file into <paramref name="outputDir"/>, which is a private, empty staging folder.
    /// Returns the files the user asked for, in order. Anything else left in the folder is treated as a companion
    /// file those outputs refer to (for example the .bin next to a .gltf).
    /// </summary>
    Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath,
        string targetExtension,
        string outputDir,
        IProgress<int>? progress = null,
        CancellationToken ct = default);
}

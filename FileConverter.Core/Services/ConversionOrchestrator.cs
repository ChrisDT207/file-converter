using System.Diagnostics;
using FileConverter.Core.Enums;
using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;
using Microsoft.Extensions.Logging;

namespace FileConverter.Core.Services;

public class ConversionOrchestrator : IConversionOrchestrator
{
    private readonly List<IFileConverter> _converters;
    private readonly IDocumentMergeService _documentMergeService;
    private readonly IDocumentSplitService _documentSplitService;
    private readonly IFileSystemService _fileSystemService;
    private readonly ILogger<ConversionOrchestrator> _logger;

    public ConversionOrchestrator(
        IEnumerable<IFileConverter> converters,
        IDocumentMergeService documentMergeService,
        IDocumentSplitService documentSplitService,
        IFileSystemService fileSystemService,
        ILogger<ConversionOrchestrator> logger)
    {
        _converters = converters.OrderByDescending(c => c.Priority).ToList();
        _documentMergeService = documentMergeService;
        _documentSplitService = documentSplitService;
        _fileSystemService = fileSystemService;
        _logger = logger;
    }

    public List<TargetOptionDto> GetAvailableTargets(string sourceExtension) =>
        ConversionRegistry.GetTargets(sourceExtension, (src, tgt) => BuildRoutes(src, tgt).Count > 0);

    public Dictionary<string, List<TargetOptionDto>> GetAllTargets() =>
        ConversionRegistry.Formats.Keys.ToDictionary(k => k, GetAvailableTargets, StringComparer.OrdinalIgnoreCase);

    public async Task<ConversionResultDto> ExecuteConversionAsync(
        ConversionRequestDto request,
        IProgress<ProgressReportDto>? progress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new ConversionResultDto { JobId = request.JobId };

        try
        {
            var outputDir = string.IsNullOrWhiteSpace(request.OutputDirectory)
                ? _fileSystemService.GetDefaultOutputDirectory()
                : _fileSystemService.EnsureDirectoryExists(request.OutputDirectory);

            switch (request.ActionType)
            {
                case FileActionType.ConvertToTargetFormat:
                    await ConvertAllAsync(outputDir, request, result, progress, ct);
                    break;

                case FileActionType.MergeDocuments:
                    await MergeAsync(outputDir, request, result, progress, ct);
                    break;

                case FileActionType.SplitDocument:
                    await SplitAsync(outputDir, request, result, progress, ct);
                    break;

                default:
                    throw new NotSupportedException($"Action '{request.ActionType}' is not supported.");
            }
        }
        catch (OperationCanceledException)
        {
            result.Errors.Add("The operation was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error executing job {JobId}", request.JobId);
            result.Errors.Add(Describe(ex));
        }

        result.DurationMs = sw.ElapsedMilliseconds;
        result.Success = result.GeneratedFilePaths.Count > 0;
        result.Message = BuildMessage(result);
        return result;
    }

    private static string BuildMessage(ConversionResultDto result)
    {
        var created = $"Created {result.GeneratedFilePaths.Count} file(s)";
        if (result.Errors.Count == 0) return result.Success ? $"{created}." : "Nothing was created.";
        return result.Success
            ? $"{created}, but {result.Errors.Count} item(s) could not be converted."
            : string.Join(" ", result.Errors);
    }

    private async Task ConvertAllAsync(
        string outputDir,
        ConversionRequestDto request,
        ConversionResultDto result,
        IProgress<ProgressReportDto>? progress,
        CancellationToken ct)
    {
        var items = request.Items is { Count: > 0 }
            ? request.Items
            : request.SourceFilePaths
                .Select(f => new ConversionItemDto { SourceFilePath = f, TargetExtension = request.TargetExtension })
                .ToList();

        if (items.Count == 0) throw new InvalidOperationException("No files were selected.");

        for (int i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(items[i].SourceFilePath);
            var target = FormatPath.Clean(items[i].TargetExtension);

            progress?.Report(new ProgressReportDto
            {
                JobId = request.JobId,
                Percentage = Math.Max(5, i * 100 / items.Count),
                CurrentFile = fileName,
                StatusText = $"Converting {fileName} to {target.ToUpperInvariant()} ({i + 1}/{items.Count})..."
            });

            var staging = CreateStagingDirectory();
            try
            {
                var outputs = await ConvertFileAsync(items[i].SourceFilePath, target, staging, ct);
                result.GeneratedFilePaths.AddRange(Publish(outputs, staging, outputDir));
                result.ProcessedFilesCount++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not convert {File} to {Target}", fileName, target);
                result.Errors.Add($"{fileName} to .{target}: {Describe(ex)}");
            }
            finally
            {
                DeleteQuietly(staging);
            }
        }

        progress?.Report(new ProgressReportDto { JobId = request.JobId, Percentage = 100, StatusText = "Finished." });
    }

    // ---------------------------------------------------------------- routing

    /// <summary>
    /// Every way to get from one format to another: full-quality converters first, then two-step routes,
    /// then last-resort converters.
    /// </summary>
    private List<string[]> BuildRoutes(string source, string target)
    {
        var routes = new List<string[]>();
        if (source == target) return routes;

        bool Has(string from, string to, bool lastResort) => _converters.Any(c =>
            c.Priority < IFileConverter.LastResortPriority == lastResort && c.IsAvailable() && c.CanConvert(from, to));

        if (Has(source, target, lastResort: false)) routes.Add(new[] { target });

        foreach (var via in ConversionRegistry.GetIntermediates(source, target))
        {
            if (via != source && via != target && Has(source, via, false) && Has(via, target, false))
            {
                routes.Add(new[] { via, target });
            }
        }

        if (Has(source, target, lastResort: true)) routes.Add(new[] { target });
        return routes;
    }

    private async Task<IReadOnlyList<string>> ConvertFileAsync(string sourcePath, string target, string staging, CancellationToken ct)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("The file could not be found.", sourcePath);
        if (new FileInfo(sourcePath).Length == 0) throw new InvalidDataException("The file is empty.");

        var source = FormatPath.GetExtension(sourcePath);
        OutputValidator.EnsureReadable(sourcePath, source);
        var routes = BuildRoutes(source, target);
        if (routes.Count == 0)
        {
            throw new NotSupportedException($"Converting .{source} to .{target} is not available on this computer.");
        }

        Exception? firstError = null;
        foreach (var route in routes)
        {
            try
            {
                if (route.Length == 1)
                {
                    return await RunStepAsync(sourcePath, target, staging, ct);
                }

                var intermediateDir = CreateStagingDirectory();
                try
                {
                    var outputs = new List<string>();
                    foreach (var part in await RunStepAsync(sourcePath, route[0], intermediateDir, ct))
                    {
                        outputs.AddRange(await RunStepAsync(part, target, staging, ct));
                    }
                    return outputs;
                }
                finally
                {
                    DeleteQuietly(intermediateDir);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Route {Route} failed for {File}", string.Join(" > ", route), sourcePath);
                firstError ??= ex;
                ClearDirectory(staging);
            }
        }

        throw firstError!;
    }

    private async Task<IReadOnlyList<string>> RunStepAsync(string sourcePath, string target, string outputDir, CancellationToken ct)
    {
        var source = FormatPath.GetExtension(sourcePath);
        Exception? firstError = null;

        foreach (var converter in _converters.Where(c => c.IsAvailable() && c.CanConvert(source, target)))
        {
            // Each attempt gets its own folder so a failed one cannot leave partial files behind.
            var attemptDir = Path.Combine(outputDir, "step_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(attemptDir);
            try
            {
                _logger.LogInformation("Converting {File} to {Target} with {Converter}", Path.GetFileName(sourcePath), target, converter.Name);
                var outputs = await converter.ConvertAsync(sourcePath, target, attemptDir, null, ct);
                OutputValidator.EnsureValid(outputs, target);
                return outputs;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "{Converter} failed on {File}", converter.Name, sourcePath);
                firstError ??= ex;
                DeleteQuietly(attemptDir);
            }
        }

        throw firstError ?? new NotSupportedException($"Converting .{source} to .{target} is not available on this computer.");
    }

    // ---------------------------------------------------------------- output handling

    /// <summary>Moves finished files to the user's folder without ever overwriting something that is already there.</summary>
    private List<string> Publish(IReadOnlyList<string> outputs, string staging, string outputDir)
    {
        var published = new List<string>();
        foreach (var group in outputs.GroupBy(o => Path.GetDirectoryName(Path.GetFullPath(o))!))
        {
            var stepDir = group.Key;
            var wanted = group.Select(Path.GetFullPath).ToList();
            var hasCompanions = Directory.EnumerateFileSystemEntries(stepDir)
                .Any(e => !wanted.Contains(Path.GetFullPath(e), StringComparer.OrdinalIgnoreCase));

            if (!hasCompanions)
            {
                foreach (var file in wanted)
                {
                    var dest = _fileSystemService.GetUniqueDestinationFilePath(
                        outputDir, FormatPath.GetBaseName(file), FormatPath.GetExtension(file));
                    File.Move(file, dest);
                    published.Add(dest);
                }
                continue;
            }

            // The outputs refer to their companions by name, so nothing here may be renamed:
            // keep the set together in its own folder.
            var folder = GetUniqueDirectory(outputDir, FormatPath.GetBaseName(wanted[0]) + "_" + FormatPath.GetExtension(wanted[0]));
            Directory.CreateDirectory(folder);
            foreach (var file in Directory.EnumerateFiles(stepDir, "*", SearchOption.AllDirectories).ToList())
            {
                var dest = Path.Combine(folder, Path.GetRelativePath(stepDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(file, dest);
                if (wanted.Contains(Path.GetFullPath(file), StringComparer.OrdinalIgnoreCase)) published.Add(dest);
            }
        }
        return published;
    }

    private static string GetUniqueDirectory(string parent, string name)
    {
        var path = Path.Combine(parent, name);
        for (int i = 1; Directory.Exists(path) || File.Exists(path); i++) path = Path.Combine(parent, $"{name} ({i})");
        return path;
    }

    private static string CreateStagingDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "FileConverter", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void ClearDirectory(string dir)
    {
        foreach (var sub in Directory.GetDirectories(dir)) DeleteQuietly(sub);
    }

    private static void DeleteQuietly(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* temp folder; the OS cleans it up */ }
    }

    private static string Describe(Exception ex)
    {
        while (ex is AggregateException or System.Reflection.TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
        return string.IsNullOrWhiteSpace(ex.Message)
            ? "The file could not be read. It may be damaged or password-protected."
            : ex.Message.Trim();
    }

    // ---------------------------------------------------------------- merge and split

    private async Task MergeAsync(
        string outputDir,
        ConversionRequestDto request,
        ConversionResultDto result,
        IProgress<ProgressReportDto>? progress,
        CancellationToken ct)
    {
        var files = request.SourceFilePaths;
        if (files.Count < 2) throw new InvalidOperationException("Select at least two files to merge.");

        var staging = CreateStagingDirectory();
        try
        {
            var pdfs = new List<string>();
            for (int i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(files[i]);
                progress?.Report(new ProgressReportDto
                {
                    JobId = request.JobId,
                    Percentage = 5 + i * 80 / files.Count,
                    CurrentFile = name,
                    StatusText = $"Preparing {name} ({i + 1}/{files.Count})..."
                });

                if (FormatPath.GetExtension(files[i]) == "pdf")
                {
                    if (!File.Exists(files[i])) throw new FileNotFoundException($"{name} could not be found.", files[i]);
                    pdfs.Add(files[i]);
                    continue;
                }

                try
                {
                    pdfs.AddRange(await ConvertFileAsync(files[i], "pdf", staging, ct));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    throw new InvalidOperationException($"{name} could not be turned into a PDF: {Describe(ex)}", ex);
                }
            }

            progress?.Report(new ProgressReportDto { JobId = request.JobId, Percentage = 90, StatusText = "Merging pages..." });

            var baseName = string.IsNullOrWhiteSpace(request.CustomOutputFileName)
                ? $"Merged_Document_{DateTime.Now:yyyyMMdd_HHmmss}"
                : Path.GetFileName(request.CustomOutputFileName);
            if (baseName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^4];

            var merged = _fileSystemService.GetUniqueDestinationFilePath(outputDir, baseName, "pdf");
            await _documentMergeService.MergePdfDocumentsAsync(pdfs, merged, ct);
            result.GeneratedFilePaths.Add(merged);
            result.ProcessedFilesCount = files.Count;
        }
        finally
        {
            DeleteQuietly(staging);
        }

        progress?.Report(new ProgressReportDto { JobId = request.JobId, Percentage = 100, StatusText = "Finished." });
    }

    private async Task SplitAsync(
        string outputDir,
        ConversionRequestDto request,
        ConversionResultDto result,
        IProgress<ProgressReportDto>? progress,
        CancellationToken ct)
    {
        var pdf = request.SourceFilePaths.FirstOrDefault(File.Exists)
                  ?? throw new FileNotFoundException("The PDF to split could not be found.");

        progress?.Report(new ProgressReportDto { JobId = request.JobId, Percentage = 30, StatusText = $"Splitting {Path.GetFileName(pdf)}..." });

        result.GeneratedFilePaths.AddRange(string.IsNullOrWhiteSpace(request.PageRangeExpression)
            ? await _documentSplitService.SplitPdfToSinglePagesAsync(pdf, outputDir, ct)
            : await _documentSplitService.SplitPdfByRangesAsync(pdf, outputDir, request.PageRangeExpression, ct));
        result.ProcessedFilesCount = 1;

        progress?.Report(new ProgressReportDto { JobId = request.JobId, Percentage = 100, StatusText = "Finished." });
    }
}

using FileConverter.Core.Models;

namespace FileConverter.Core.Interfaces;

public interface IConversionOrchestrator
{
    Task<ConversionResultDto> ExecuteConversionAsync(
        ConversionRequestDto request,
        IProgress<ProgressReportDto>? progress = null,
        CancellationToken ct = default);

    /// <summary>Targets that can really be produced on this machine for the given source extension.</summary>
    List<TargetOptionDto> GetAvailableTargets(string sourceExtension);

    Dictionary<string, List<TargetOptionDto>> GetAllTargets();
}

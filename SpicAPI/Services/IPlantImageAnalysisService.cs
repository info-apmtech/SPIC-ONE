using SPIC.Core.DTOs;
namespace SpicAPI.Services;

public interface IPlantImageAnalysisService
{
    Task<PlantAnalysisResultDto> AnalyzeAsync(byte[] imageBytes, CancellationToken cancellationToken);
}

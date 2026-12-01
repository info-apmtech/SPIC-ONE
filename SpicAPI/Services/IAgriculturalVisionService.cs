using SPIC.Core.DTOs;

namespace SpicAPI.Services;

public interface IAgriculturalVisionService
{
    bool IsConfigured { get; }
    Task<PlantAnalysisResultDto?> AnalyzeAsync(byte[] image, string mimeType,
        string selectedCategory, string userCrop, CancellationToken cancellationToken);
}

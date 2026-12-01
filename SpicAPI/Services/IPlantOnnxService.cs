using SPIC.Core.DTOs;

namespace SpicAPI.Services;

public interface IPlantOnnxService
{
    PlantAnalysisResultDto Analyze(byte[] imageBytes);
}

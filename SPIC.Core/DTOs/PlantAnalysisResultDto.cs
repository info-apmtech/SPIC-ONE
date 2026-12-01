namespace SPIC.Core.DTOs;

// Original properties retained for existing clients; new fields are additive.
public sealed class PlantAnalysisResultDto
{
    public string PlantName { get; set; } = "Unknown";
    public string PlantPart { get; set; } = "Unknown";
    public string DiseaseName { get; set; } = "Not assessed";
    public string HealthStatus { get; set; } = "Not assessed";
    public float ModelScorePercent { get; set; }
    public bool RequiresReview { get; set; } = true;
    public string Message { get; set; } = "";
    public string ImageCategory { get; set; } = "Other";
    public bool ModelScoreAvailable { get; set; }
    public bool DiseaseAssessmentAvailable { get; set; }
    public string AnalysisSource { get; set; } = "Image intake only";

    public string[] VisibleSymptoms { get; set; } = [];
    public string[] PossibleCauses { get; set; } = [];
    public string[] Recommendations { get; set; } = [];
    public string[] Prevention { get; set; } = [];
    public string AssessmentStatus { get; set; } = "Not assessed";
    public bool PlantIdentificationAvailable { get; set; }
}

using System.Collections.Generic;

namespace SPIC.Core.DTOs;

public sealed class DetailedAgricultureResult
{
    public string AnalysisType { get; set; } = "general";
    public string Status { get; set; } = "Requires model";
    public string Subject { get; set; } = "Not identified";
    public string Category { get; set; } = "Not identified";
    public string PlantPart { get; set; } = "Not identified";
    public string Health { get; set; } = "Not assessed";
    public string PossibleDisease { get; set; } = "Not established";
    public string AnalysisSource { get; set; } = "No image-capable model configured";
    public string MethodNote { get; set; } = "";
    public List<string> Observations { get; set; } = new();
    public List<string> Recommendations { get; set; } = new();
    public List<AnalysisMetric> Metrics { get; set; } = new();
    public List<AnalysisDetection> Detections { get; set; } = new();
    public List<string> MissingRequirements { get; set; } = new();
}

public sealed class AnalysisMetric
{
    public string Name { get; set; } = "";
    public double? Value { get; set; }
    public string Unit { get; set; } = "";
    public string Method { get; set; } = "";
    public string Status { get; set; } = "Unavailable";
}

public sealed class AnalysisDetection
{
    public string Label { get; set; } = "";
    public double? ConfidencePercent { get; set; }
    public int[]? BoundingBox { get; set; }
    public string Source { get; set; } = "";
}

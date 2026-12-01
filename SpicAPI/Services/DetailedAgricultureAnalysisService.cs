using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using SPIC.Core.DTOs;

namespace SpicAPI.Services;

/// <summary>
/// Evidence-gated analysis. RGB green coverage is a color proxy, not crop canopy segmentation.
/// Detection/segmentation, biomass, physical scale, and multispectral indices are NOT fabricated.
/// </summary>
public sealed class DetailedAgricultureAnalysisService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<DetailedAgricultureAnalysisService> _logger;
    private static readonly HashSet<string> Modes = new(StringComparer.OrdinalIgnoreCase)
        { "auto", "leaf", "canopy", "fruit", "seed", "satellite" };

    public DetailedAgricultureAnalysisService(IServiceProvider services, ILogger<DetailedAgricultureAnalysisService> logger)
    {
        _services = services;
        _logger = logger;
    }

    public static bool IsValidMode(string mode) => Modes.Contains(mode);

    public async Task<DetailedAgricultureResult> AnalyzeAsync(byte[] bytes, string mime,
        string requestedMode, string? knownCrop, CancellationToken ct)
    {
        var mode = requestedMode.ToLowerInvariant();
        var result = new DetailedAgricultureResult { AnalysisType = mode };
        // Direct-ONNX classification path; never requires an HTTP VLM service.
        // Identity is a candidate from the model training classes, not guaranteed truth.
        var cropService = _services.GetService<LocalAgricultureOnnxService>();
        if (cropService is not null)
        {
            try
            {
                var candidate = cropService.AnalyzeAuto(bytes);
                if (candidate.PlantIdentificationAvailable)
                {
                    result.Subject = candidate.PlantName;
                    result.Category = candidate.ImageCategory;
                    result.PlantPart = candidate.PlantPart;
                    result.Status = "Preliminary offline ONNX classification";
                    result.AnalysisSource = candidate.AnalysisSource;
                    result.Observations.Add("Identification is a model candidate; visually verify crop and plant part.");
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Local crop recognition failed"); }
        }
        // Fully offline build: do not invoke any remote vision-language endpoint.
        // A dedicated crop-recognition ONNX model is required for broad identity.
        if (result.Subject == "Not identified")
            result.MissingRequirements.Add("Broad crop/object identification requires a compatible trained local ONNX identity model with matching labels and preprocessing.");

        // Optional postprocessed detector outputs are real model predictions (not demos).
        var detectors = _services.GetService<OfflineOnnxBoxDetector>();
        bool detected = false;
        if ((mode is "fruit" or "seed" or "leaf") && detectors is not null)
        {
            if (detectors.TryDetect(mode, bytes, out var boxes))
            {
                detected = true;
                result.Detections.AddRange(boxes);
                if (mode == "fruit")
                {
                    result.Metrics.Add(new AnalysisMetric
                    {
                        Name = "Detected fruit instances",
                        Value = boxes.Count,
                        Unit = "fruits",
                        Method = "Configured ONNX box detector; visible instances only",
                        Status = "Model prediction"
                    });
                    // Ripe counts only with a model that explicitly emits distinct ripe/unripe classes.
                    int ripe = boxes.Count(x => x.Label.Equals("ripe", StringComparison.OrdinalIgnoreCase));
                    int unripe = boxes.Count(x => x.Label.Equals("unripe", StringComparison.OrdinalIgnoreCase));
                    if (ripe + unripe == boxes.Count && boxes.Count > 0)
                        result.Metrics.Add(new AnalysisMetric
                        {
                            Name = "Ripe fraction of detected fruits",
                            Value = Math.Round(100d * ripe / boxes.Count, 1),
                            Unit = "%",
                            Method = "Ratio of explicitly labeled ripe/unripe detections",
                            Status = "Model prediction"
                        });
                }
                if (mode == "seed")
                    result.Metrics.Add(new AnalysisMetric
                    {
                        Name = "Detected kernel instances",
                        Value = boxes.Count,
                        Unit = "kernels",
                        Method = "Configured ONNX box detector; image-visible candidates only",
                        Status = "Model prediction"
                    });
                if (mode == "leaf")
                    result.MissingRequirements.Add("Affected leaf area % needs lesion pixel masks. Detector boxes do not measure lesion area.");
                if (result.Detections.Count > 0) result.Status = "Offline ONNX object detection (preliminary)";
            }
        }

        // Explicit mode required for measurement: an image classifier does not reliably
        // determine camera geometry or whether a scene is suitable for canopy metrics.
        if (mode == "canopy")
        {
            var coverage = ComputeGreenPixelFraction(bytes);
            result.Metrics.Add(new AnalysisMetric
            {
                Name = "RGB green-pixel fraction",
                Value = coverage,
                Unit = "%",
                Method = "Simple green-excess/color threshold; NOT validated canopy segmentation",
                Status = "Exploratory proxy"
            });
            result.MissingRequirements.Add("True canopy cover/weed area: calibrated crop/soil/weed segmentation model and suitable overhead image.");
            result.MissingRequirements.Add("Biomass (kg/m2): field-calibrated regression with plant height, growth stage and ground-truth measurements.");
        }
        else if (mode == "leaf")
        {
            result.Metrics.Add(Unavailable("Affected leaf area", "%", "Requires leaf and lesion segmentation masks."));
            result.Metrics.Add(Unavailable("Disease confidence", "%", "Requires a trained, calibrated disease classifier."));
            result.MissingRequirements.Add("Lesion bounding boxes: trained detection model; no boxes are inferred from color alone.");
            // Preserve existing confirmed-crop PlantVillage support where provided.
            if (!string.IsNullOrWhiteSpace(knownCrop) &&
                new[] { "Tomato", "Potato", "Bell Pepper" }.Contains(knownCrop.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var legacy = _services.GetService<IPlantOnnxService>();
                    if (legacy is not null)
                    {
                        var prediction = legacy.Analyze(bytes);
                        if (prediction.DiseaseAssessmentAvailable &&
                            prediction.PlantName.Equals(knownCrop.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            result.Subject = knownCrop.Trim();
                            result.Category = "Leaf";
                            result.PlantPart = "Leaf (user supplied)";
                            result.PossibleDisease = prediction.DiseaseName + " (preliminary)";
                            result.Health = prediction.HealthStatus;
                            result.AnalysisSource += " + PlantVillage leaf classifier";
                            result.Status = "Preliminary leaf-classification result";
                            result.Metrics.RemoveAll(x => x.Name == "Disease confidence");
                            if (prediction.ModelScoreAvailable)
                                result.Metrics.Add(new AnalysisMetric
                                {
                                    Name = "Disease class score",
                                    Value = Math.Round(prediction.ModelScorePercent, 1),
                                    Unit = "%",
                                    Method = "PlantVillage classifier; NOT diagnostic accuracy",
                                    Status = "Model prediction"
                                });
                        }
                    }
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Existing PlantVillage model failed during detailed analysis"); }
            }
        }
        else if (mode == "fruit")
        {
            if (!detected) result.Metrics.Add(Unavailable("Fruit count", "fruits", "Configure a compatible fruit ONNX box detector."));
            if (!result.Metrics.Any(x => x.Name == "Ripe fraction of detected fruits"))
                result.Metrics.Add(Unavailable("Ripe share", "%", "Requires a detector trained with ripe/unripe labels."));
            result.Metrics.Add(Unavailable("Mean fruit weight", "g", "Requires scale/depth and calibrated fruit-weight model."));
            result.MissingRequirements.Add("Harvest timing: variety, environment and maturity validation required.");
        }
        else if (mode == "seed")
        {
            if (!detected) result.Metrics.Add(Unavailable("Kernel count", "kernels", "Configure a compatible seed ONNX box detector."));
            result.Metrics.Add(Unavailable("Intact kernels", "%", "Requires defect classifier and kernel count."));
            result.Metrics.Add(Unavailable("Mean kernel length", "mm", "Requires reference ruler or calibrated pixels-per-mm."));
            result.MissingRequirements.Add("Use evenly spread kernels on a contrasting tray and include a ruler for physical measurements.");
        }
        else if (mode == "satellite")
        {
            result.Metrics.Add(Unavailable("NDVI", "index", "Requires registered NIR and red reflectance bands."));
            result.Metrics.Add(Unavailable("NDVI change", "index", "Requires at least two dated, comparable multispectral scenes."));
            result.MissingRequirements.Add("A JPEG/PNG RGB screenshot cannot produce true NDVI, crop type or forecast without georeferenced spectral/time-series data.");
        }
        else
        {
            result.MissingRequirements.Add("Automatic routing to specialist analyses requires a validated image-type classifier; choose a mode for a specific measurement.");
        }

        result.MethodNote = "Model scores are not clinical/diagnostic accuracy. Boxes are not masks. Missing metrics remain null, never invented.";
        return result;
    }

    private static AnalysisMetric Unavailable(string name, string unit, string reason) =>
        new() { Name = name, Unit = unit, Method = reason, Status = "Unavailable", Value = null };

    internal static double ComputeGreenPixelFraction(byte[] bytes)
    {
        using var image = SKBitmap.Decode(bytes) ?? throw new InvalidDataException("Invalid image");
        int width = image.Width, height = image.Height;
        if (width < 1 || height < 1 || (long)width * height > 20_000_000)
            throw new InvalidDataException("Invalid image dimensions");
        long matching = 0, valid = 0;
        int step = Math.Max(1, (int)Math.Sqrt((double)width * height / 350_000));
        for (var y = 0; y < height; y += step)
            for (var x = 0; x < width; x += step)
            {
                var p = image.GetPixel(x, y);
                if (p.Alpha < 128) continue;
                valid++;
                // Deliberately labeled color proxy; not a plant/weed segmentation model.
                double exg = 2.0 * p.Green - p.Red - p.Blue;
                if (exg > 25 && p.Green > 45 && p.Green > p.Red * 1.12 && p.Green > p.Blue * 1.05)
                    matching++;
            }
        return valid == 0 ? 0 : Math.Round(100.0 * matching / valid, 1);
    }
}
